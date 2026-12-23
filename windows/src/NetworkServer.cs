using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace WiFiMic
{
    public class ConnectedClientInfo
    {
        public string PhoneId { get; set; }
        public string PhoneName { get; set; }
        public string IpAddress { get; set; }
        public int BatteryPercent { get; set; }
        public bool RemoteMuted { get; set; }
        public DateTime ConnectedAt { get; set; }
    }

    public class NetworkServer : IDisposable
    {
        public const int DiscoveryPort = 48520;
        public const int ControlPort = 48521;
        public const int AudioPort = 48522;

        private readonly AppConfig _config;
        private readonly AudioEngine _audio;
        private readonly object _stateLock = new object();

        private volatile bool _running = true;
        private UdpClient _discoveryUdp;
        private UdpClient _audioUdp;
        private TcpListener _controlListener;

        private Thread _beaconThread;
        private Thread _discoveryRecvThread;
        private Thread _controlAcceptThread;
        private Thread _audioRecvThread;

        private long _activeSessionId = 0;
        private TcpClient _activeTcpClient;
        private StreamWriter _activeWriter;
        private ConnectedClientInfo _activeClient;
        private uint _lastSeq = 0;
        private bool _hasSeq = false;
        private long _packetsReceived = 0;
        private volatile bool _pcMuted = false;

        public Func<string, string, bool> ConfirmPairHandler { get; set; }
        public event Action StateChanged;
        public event Action PairedDevicesChanged;
        public event Action<string> ActivityLogged;

        public ConnectedClientInfo ActiveClient
        {
            get { lock (_stateLock) { return _activeClient; } }
        }

        public long PacketsReceived { get { return Interlocked.Read(ref _packetsReceived); } }

        public bool PcMuted
        {
            get { return _pcMuted; }
            set
            {
                _pcMuted = value;
                _audio.Muted = value;
                SendControlLine("MUTE\t" + (value ? "1" : "0"));
            }
        }

        public NetworkServer(AppConfig config, AudioEngine audio)
        {
            _config = config;
            _audio = audio;
        }

        public void Start()
        {
            _discoveryUdp = new UdpClient(DiscoveryPort);
            _discoveryUdp.EnableBroadcast = true;

            _audioUdp = new UdpClient(AudioPort);
            try { _audioUdp.Client.ReceiveBufferSize = 256 * 1024; } catch { }

            _controlListener = new TcpListener(IPAddress.Any, ControlPort);
            _controlListener.Start();

            _beaconThread = new Thread(BeaconLoop) { IsBackground = true, Name = "WiFiMicBeacon" };
            _discoveryRecvThread = new Thread(DiscoveryRecvLoop) { IsBackground = true, Name = "WiFiMicDiscoveryRecv" };
            _controlAcceptThread = new Thread(ControlAcceptLoop) { IsBackground = true, Name = "WiFiMicControlAccept" };
            _audioRecvThread = new Thread(AudioRecvLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "WiFiMicAudioRecv" };

            _beaconThread.Start();
            _discoveryRecvThread.Start();
            _controlAcceptThread.Start();
            _audioRecvThread.Start();
        }

        private void Log(string msg)
        {
            if (ActivityLogged != null) ActivityLogged(msg);
        }

        private class LanInterfaceInfo
        {
            public IPAddress Address;
            public IPAddress Broadcast;
            public string Name;
            public int Score;
        }

        private static bool IsVirtualOrVpnAdapter(NetworkInterface ni, IPAddress ip)
        {
            string name = (ni.Name + " " + ni.Description).ToUpperInvariant();
            if (name.Contains("VIRTUALBOX") || name.Contains("VMWARE") || name.Contains("HYPER-V") ||
                name.Contains("VETHERNET") || name.Contains("LOOPBACK") || name.Contains("TAP-") ||
                name.Contains("TUN") || name.Contains("WINTUN") || name.Contains("WIREGUARD") ||
                name.Contains("OPENVPN") || name.Contains("NETMOD") || name.Contains("SING-BOX") ||
                name.Contains("CLASH") || name.Contains("VPN") || name.Contains("TAILSCALE") ||
                name.Contains("ZEROTIER") || name.Contains("DOCKER") || name.Contains("WSL"))
                return true;

            byte[] b = ip.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 192 && b[1] == 168 && b[2] == 56) return true;
            return false;
        }

        private static List<LanInterfaceInfo> GetLanInterfaces()
        {
            var list = new List<LanInterfaceInfo>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    var props = ni.GetIPProperties();
                    bool hasGateway = props.GatewayAddresses != null && props.GatewayAddresses.Count > 0;
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] ipBytes = ua.Address.GetAddressBytes();
                        if (ipBytes[0] == 169 && ipBytes[1] == 254) continue;

                        bool virt = IsVirtualOrVpnAdapter(ni, ua.Address);
                        int score = 0;
                        if (!virt) score += 100;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 50;
                        else if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet && !virt) score += 30;
                        if (hasGateway) score += 20;

                        IPAddress bcast = IPAddress.Broadcast;
                        if (ua.IPv4Mask != null)
                        {
                            byte[] maskBytes = ua.IPv4Mask.GetAddressBytes();
                            byte[] bb = new byte[4];
                            for (int i = 0; i < 4; i++) bb[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                            bcast = new IPAddress(bb);
                        }

                        list.Add(new LanInterfaceInfo
                        {
                            Address = ua.Address,
                            Broadcast = bcast,
                            Name = ni.Name,
                            Score = score
                        });
                    }
                }
            }
            catch { }

            list.Sort((a, b) => b.Score.CompareTo(a.Score));
            return list;
        }

        public static string GetPreferredLanIpDisplay()
        {
            var list = GetLanInterfaces();
            if (list.Count == 0) return "No active Wi-Fi/LAN";
            var primary = new List<string>();
            foreach (var item in list)
            {
                if (item.Score >= 100)
                {
                    primary.Add(item.Name + ": " + item.Address.ToString());
                }
            }
            if (primary.Count > 0) return string.Join("  |  ", primary);
            return list[0].Name + ": " + list[0].Address.ToString();
        }

        public static List<string> GetLocalIPv4Addresses()
        {
            var ips = new List<string>();
            foreach (var item in GetLanInterfaces())
            {
                ips.Add(item.Address.ToString());
            }
            return ips;
        }

        private byte[] BuildHostBeacon()
        {
            string msg = string.Format("WMIC_HOST\tv1\t{0}\t{1}\t{2}\t{3}",
                _config.PcId,
                ConfigStore.Sanitize(_config.PcName),
                ControlPort,
                AudioPort);
            return Encoding.UTF8.GetBytes(msg);
        }

        private void BeaconLoop()
        {
            while (_running)
            {
                try
                {
                    byte[] payload = BuildHostBeacon();
                    var ifaces = GetLanInterfaces();
                    bool sentPerIface = false;
                    foreach (var iface in ifaces)
                    {
                        if (iface.Score < 100) continue;
                        try
                        {
                            // Bind sender to Wi-Fi/LAN IP so Windows sends broadcast out LAN even when VPN is active
                            using (var sender = new UdpClient(new IPEndPoint(iface.Address, 0)))
                            {
                                sender.EnableBroadcast = true;
                                sender.Send(payload, payload.Length, new IPEndPoint(iface.Broadcast, DiscoveryPort));
                                sentPerIface = true;
                            }
                        }
                        catch { }
                    }
                    if (!sentPerIface)
                    {
                        try { _discoveryUdp.Send(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort)); } catch { }
                    }
                }
                catch { }
                Thread.Sleep(2000);
            }
        }

        private void DiscoveryRecvLoop()
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            while (_running)
            {
                try
                {
                    byte[] data = _discoveryUdp.Receive(ref remote);
                    string text = Encoding.UTF8.GetString(data);
                    if (text.StartsWith("WMIC_PROBE\t"))
                    {
                        byte[] reply = BuildHostBeacon();
                        _discoveryUdp.Send(reply, reply.Length, remote);
                        Log("UDP probe from " + remote.Address);
                    }
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(100);
                }
            }
        }

        private void ControlAcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _controlListener.AcceptTcpClient();
                    var t = new Thread(() => HandleControlClient(client))
                    {
                        IsBackground = true,
                        Name = "WiFiMicControlClient"
                    };
                    t.Start();
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(100);
                }
            }
        }

        private void HandleControlClient(TcpClient client)
        {
            bool isActiveSession = false;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 9000;
                string remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();

                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
                {
                    string firstLine = reader.ReadLine();
                    if (string.IsNullOrEmpty(firstLine)) return;

                    var parts = firstLine.Split('\t');
                    string cmd = parts[0];

                    if (cmd == "INFO")
                    {
                        writer.WriteLine(string.Format("WMIC_HOST\tv1\t{0}\t{1}\t{2}\t{3}",
                            _config.PcId, ConfigStore.Sanitize(_config.PcName), ControlPort, AudioPort));
                        Log("Info probe from " + remoteIp);
                        return;
                    }

                    if (cmd == "PAIR_REQ" && parts.Length >= 3)
                    {
                        string phoneId = ConfigStore.Sanitize(parts[1]);
                        string phoneName = ConfigStore.Sanitize(parts[2]);
                        Log("Pair request from " + phoneName + " (" + remoteIp + ")...");

                        bool allowed = false;
                        PairedDevice existing = null;
                        lock (_stateLock)
                        {
                            existing = _config.PairedDevices.Find(d => d.PhoneId == phoneId);
                        }

                        if (existing != null)
                        {
                            allowed = true;
                        }
                        else if (ConfirmPairHandler != null)
                        {
                            client.ReceiveTimeout = 45000;
                            allowed = ConfirmPairHandler(phoneId, phoneName);
                        }

                        if (allowed)
                        {
                            string token;
                            lock (_stateLock)
                            {
                                existing = _config.PairedDevices.Find(d => d.PhoneId == phoneId);
                                if (existing == null)
                                {
                                    token = ConfigStore.GenerateToken();
                                    _config.PairedDevices.Add(new PairedDevice
                                    {
                                        PhoneId = phoneId,
                                        PhoneName = phoneName,
                                        Token = token,
                                        PairedAt = DateTime.UtcNow
                                    });
                                }
                                else
                                {
                                    existing.PhoneName = phoneName;
                                    token = existing.Token;
                                }
                                ConfigStore.Save(_config);
                            }
                            if (PairedDevicesChanged != null) PairedDevicesChanged();
                            writer.WriteLine(string.Format("PAIR_OK\t{0}\t{1}\t{2}",
                                _config.PcId, ConfigStore.Sanitize(_config.PcName), token));
                            Log("Paired with " + phoneName + " (" + remoteIp + ")");
                        }
                        else
                        {
                            writer.WriteLine("PAIR_DENY");
                            Log("Pair declined for " + phoneName);
                        }
                        return;
                    }

                    if (cmd == "AUTH" && parts.Length >= 4)
                    {
                        string phoneId = ConfigStore.Sanitize(parts[1]);
                        string phoneName = ConfigStore.Sanitize(parts[2]);
                        string token = parts[3].Trim();

                        PairedDevice dev;
                        lock (_stateLock)
                        {
                            dev = _config.PairedDevices.Find(d => d.PhoneId == phoneId && d.Token == token);
                        }

                        if (dev == null)
                        {
                            writer.WriteLine("AUTH_REVOKED");
                            Log("Rejected unpaired device " + phoneName + " (" + remoteIp + ")");
                            return;
                        }

                        long sessionId = GenerateSessionId();
                        lock (_stateLock)
                        {
                            if (dev.PhoneName != phoneName)
                            {
                                dev.PhoneName = phoneName;
                                ConfigStore.Save(_config);
                            }
                            CloseActiveSessionLocked(false);
                            _activeSessionId = sessionId;
                            _activeTcpClient = client;
                            _activeWriter = writer;
                            _hasSeq = false;
                            _lastSeq = 0;
                            Interlocked.Exchange(ref _packetsReceived, 0);
                            _activeClient = new ConnectedClientInfo
                            {
                                PhoneId = phoneId,
                                PhoneName = phoneName,
                                IpAddress = remoteIp,
                                BatteryPercent = -1,
                                RemoteMuted = false,
                                ConnectedAt = DateTime.Now
                            };
                            isActiveSession = true;
                        }

                        _audio.ClearBuffer();
                        writer.WriteLine(string.Format("AUTH_OK\t{0:x16}\t{1}\t{2}",
                            sessionId, AudioPort, AudioEngine.SampleRate));
                        Log("Connected: " + phoneName + " (" + remoteIp + ")");
                        if (StateChanged != null) StateChanged();

                        string line;
                        while (_running && (line = reader.ReadLine()) != null)
                        {
                            var p = line.Split('\t');
                            if (p[0] == "PING")
                            {
                                bool remoteMuted = p.Length >= 2 && p[1] == "1";
                                int batt = -1;
                                if (p.Length >= 3) int.TryParse(p[2], out batt);
                                lock (_stateLock)
                                {
                                    if (_activeClient != null)
                                    {
                                        _activeClient.RemoteMuted = remoteMuted;
                                        _activeClient.BatteryPercent = batt;
                                    }
                                }
                                writer.WriteLine("PONG\t" + (_pcMuted ? "1" : "0"));
                                if (StateChanged != null) StateChanged();
                            }
                            else if (p[0] == "BYE")
                            {
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Timeout or network drop
            }
            finally
            {
                if (isActiveSession)
                {
                    lock (_stateLock)
                    {
                        if (_activeTcpClient == client)
                        {
                            _activeSessionId = 0;
                            _activeTcpClient = null;
                            _activeWriter = null;
                            _activeClient = null;
                        }
                    }
                    _audio.ClearBuffer();
                    Log("Phone disconnected");
                    if (StateChanged != null) StateChanged();
                }
                try { client.Close(); } catch { }
            }
        }

        private void AudioRecvLoop()
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            const int expectedLen = 16 + AudioEngine.FrameBytes;
            while (_running)
            {
                try
                {
                    byte[] pkt = _audioUdp.Receive(ref remote);
                    if (pkt.Length != expectedLen) continue;
                    if (pkt[0] != 0x57 || pkt[1] != 0x4D || pkt[2] != 0x49 || pkt[3] != 0x43) continue;

                    long activeSid = Interlocked.Read(ref _activeSessionId);
                    if (activeSid == 0) continue;

                    long pktSid = ReadInt64BE(pkt, 4);
                    if (pktSid != activeSid) continue;

                    uint seq = ReadUInt32BE(pkt, 12);
                    if (_hasSeq)
                    {
                        int diff = unchecked((int)(seq - _lastSeq));
                        if (diff <= 0 && diff > -1000) continue;
                    }
                    _hasSeq = true;
                    _lastSeq = seq;

                    byte[] pcm = new byte[AudioEngine.FrameBytes];
                    Buffer.BlockCopy(pkt, 16, pcm, 0, AudioEngine.FrameBytes);
                    _audio.PushFrame(pcm);
                    Interlocked.Increment(ref _packetsReceived);
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(5);
                }
            }
        }

        public void DisconnectActive()
        {
            lock (_stateLock)
            {
                CloseActiveSessionLocked(false);
            }
            _audio.ClearBuffer();
            if (StateChanged != null) StateChanged();
        }

        public void UnpairDevice(string phoneId)
        {
            lock (_stateLock)
            {
                _config.PairedDevices.RemoveAll(d => d.PhoneId == phoneId);
                ConfigStore.Save(_config);
                if (_activeClient != null && _activeClient.PhoneId == phoneId)
                {
                    CloseActiveSessionLocked(true);
                }
            }
            _audio.ClearBuffer();
            if (PairedDevicesChanged != null) PairedDevicesChanged();
            if (StateChanged != null) StateChanged();
        }

        private void CloseActiveSessionLocked(bool sendUnpair)
        {
            if (sendUnpair && _activeWriter != null)
            {
                try { _activeWriter.WriteLine("UNPAIR"); } catch { }
            }
            _activeSessionId = 0;
            if (_activeTcpClient != null)
            {
                try { _activeTcpClient.Close(); } catch { }
                _activeTcpClient = null;
            }
            _activeWriter = null;
            _activeClient = null;
        }

        private void SendControlLine(string line)
        {
            lock (_stateLock)
            {
                if (_activeWriter != null)
                {
                    try { _activeWriter.WriteLine(line); } catch { }
                }
            }
        }

        private static long GenerateSessionId()
        {
            byte[] b = new byte[8];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            long val = BitConverter.ToInt64(b, 0);
            return val == 0 ? 1 : val;
        }

        private static long ReadInt64BE(byte[] b, int offset)
        {
            long v = 0;
            for (int i = 0; i < 8; i++)
                v = (v << 8) | b[offset + i];
            return v;
        }

        private static uint ReadUInt32BE(byte[] b, int offset)
        {
            return ((uint)b[offset] << 24) |
                   ((uint)b[offset + 1] << 16) |
                   ((uint)b[offset + 2] << 8) |
                   b[offset + 3];
        }

        public void Dispose()
        {
            _running = false;
            lock (_stateLock) { CloseActiveSessionLocked(false); }
            try { if (_discoveryUdp != null) _discoveryUdp.Close(); } catch { }
            try { if (_audioUdp != null) _audioUdp.Close(); } catch { }
            try { if (_controlListener != null) _controlListener.Stop(); } catch { }
        }
    }
}
