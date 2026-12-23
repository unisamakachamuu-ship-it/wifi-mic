using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using WiFiMic;

internal static class ProtocolVerify
{
    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("ASSERTION FAILED: " + msg);
    }

    public static void Main()
    {
        Console.WriteLine("Running WiFiMic protocol & audio engine integration test...");

        var cfg = new AppConfig
        {
            PcId = "testpc01",
            PcName = "TEST-PC",
            GainPercent = 100
        };

        using (var audio = new AudioEngine())
        using (var server = new NetworkServer(cfg, audio))
        {
            server.ConfirmPairHandler = (phoneId, phoneName) => phoneId == "phone123";
            server.Start();

            // 1. Test UDP Discovery Probe -> WMIC_HOST reply
            using (var udp = new UdpClient())
            {
                udp.Client.ReceiveTimeout = 3000;
                byte[] probe = Encoding.UTF8.GetBytes("WMIC_PROBE\tv1\tphone123\tTestPhone\t*");
                udp.Send(probe, probe.Length, new IPEndPoint(IPAddress.Loopback, NetworkServer.DiscoveryPort));

                var ep = new IPEndPoint(IPAddress.Any, 0);
                byte[] respBytes = udp.Receive(ref ep);
                string resp = Encoding.UTF8.GetString(respBytes);
                Console.WriteLine("Discovery reply: " + resp);
                Assert(resp.StartsWith("WMIC_HOST\tv1\ttestpc01\tTEST-PC\t48521\t48522"), "Unexpected discovery reply");
            }

            // 1b. Test TCP INFO command (for VPN / UDP-blocked direct IP probe)
            using (var tcp = new TcpClient("127.0.0.1", NetworkServer.ControlPort))
            using (var stream = tcp.GetStream())
            using (var w = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            using (var r = new StreamReader(stream, Encoding.UTF8))
            {
                w.WriteLine("INFO");
                string infoLine = r.ReadLine();
                Console.WriteLine("TCP INFO reply: " + infoLine);
                Assert(infoLine != null && infoLine.StartsWith("WMIC_HOST\tv1\ttestpc01\tTEST-PC\t48521\t48522"), "Expected WMIC_HOST from TCP INFO");
            }

            // 2. Test Denied Pairing
            using (var tcp = new TcpClient("127.0.0.1", NetworkServer.ControlPort))
            using (var stream = tcp.GetStream())
            using (var w = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            using (var r = new StreamReader(stream, Encoding.UTF8))
            {
                w.WriteLine("PAIR_REQ\tbadphone\tRoguePhone");
                string line = r.ReadLine();
                Console.WriteLine("Denied pair reply: " + line);
                Assert(line == "PAIR_DENY", "Expected PAIR_DENY");
            }

            // 3. Test Allowed Pairing
            string token;
            using (var tcp = new TcpClient("127.0.0.1", NetworkServer.ControlPort))
            using (var stream = tcp.GetStream())
            using (var w = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            using (var r = new StreamReader(stream, Encoding.UTF8))
            {
                w.WriteLine("PAIR_REQ\tphone123\tTestPhone");
                string line = r.ReadLine();
                Console.WriteLine("Allowed pair reply: " + line);
                Assert(line != null && line.StartsWith("PAIR_OK\ttestpc01\tTEST-PC\t"), "Expected PAIR_OK");
                token = line.Split('\t')[3];
            }

            // 4. Test Bad Token Rejection
            using (var tcp = new TcpClient("127.0.0.1", NetworkServer.ControlPort))
            using (var stream = tcp.GetStream())
            using (var w = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            using (var r = new StreamReader(stream, Encoding.UTF8))
            {
                w.WriteLine("AUTH\tphone123\tTestPhone\twrongtoken\t48522\t48000\t1");
                string line = r.ReadLine();
                Console.WriteLine("Bad auth reply: " + line);
                Assert(line == "AUTH_REVOKED", "Expected AUTH_REVOKED");
            }

            // 5. Test Valid Auth + Heartbeat + UDP Audio Streaming
            using (var tcp = new TcpClient("127.0.0.1", NetworkServer.ControlPort))
            using (var stream = tcp.GetStream())
            using (var w = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            using (var r = new StreamReader(stream, Encoding.UTF8))
            using (var audioUdp = new UdpClient())
            {
                w.WriteLine("AUTH\tphone123\tTestPhone\t" + token + "\t48522\t48000\t1");
                string line = r.ReadLine();
                Console.WriteLine("Valid auth reply: " + line);
                Assert(line != null && line.StartsWith("AUTH_OK\t"), "Expected AUTH_OK");
                long sessionId = Convert.ToInt64(line.Split('\t')[1], 16);

                w.WriteLine("PING\t0\t88");
                string pong = r.ReadLine();
                Console.WriteLine("Heartbeat reply: " + pong);
                Assert(pong == "PONG\t0", "Expected PONG\\t0");
                Assert(server.ActiveClient != null && server.ActiveClient.BatteryPercent == 88, "Battery telemetry mismatch");

                // Send 5 frames of 440Hz sine PCM16 (20ms each)
                byte[] pkt = new byte[16 + AudioEngine.FrameBytes];
                pkt[0] = 0x57; pkt[1] = 0x4D; pkt[2] = 0x49; pkt[3] = 0x43;
                for (int i = 0; i < 8; i++)
                    pkt[4 + i] = (byte)((sessionId >> (56 - i * 8)) & 0xFF);

                for (uint seq = 0; seq < 5; seq++)
                {
                    pkt[12] = (byte)((seq >> 24) & 0xFF);
                    pkt[13] = (byte)((seq >> 16) & 0xFF);
                    pkt[14] = (byte)((seq >> 8) & 0xFF);
                    pkt[15] = (byte)(seq & 0xFF);

                    for (int s = 0; s < AudioEngine.FrameSamples; s++)
                    {
                        short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * s / AudioEngine.SampleRate) * 12000);
                        pkt[16 + s * 2] = (byte)(sample & 0xFF);
                        pkt[16 + s * 2 + 1] = (byte)((sample >> 8) & 0xFF);
                    }
                    audioUdp.Send(pkt, pkt.Length, new IPEndPoint(IPAddress.Loopback, NetworkServer.AudioPort));
                    Thread.Sleep(20);
                }

                Thread.Sleep(150);
                Console.WriteLine("Packets received: " + server.PacketsReceived + ", Frames played: " + audio.FramesPlayed + ", VU level: " + audio.CurrentLevel);
                Assert(server.PacketsReceived == 5, "Expected 5 UDP audio packets");
                Assert(audio.FramesPlayed >= 3, "Expected audio engine to process frames");
                Assert(audio.CurrentLevel > 0.05f, "Expected non-zero VU level");

                w.WriteLine("BYE");
            }

            Thread.Sleep(150);
            Assert(server.ActiveClient == null, "Expected client disconnected after BYE");
        }

        Console.WriteLine("ALL PROTOCOL & AUDIO TESTS PASSED!");
    }
}
