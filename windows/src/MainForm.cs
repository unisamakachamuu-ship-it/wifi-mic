using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace WiFiMic
{
    public class MainForm : Form
    {
        private readonly AppConfig _config;
        private readonly AudioEngine _audio;
        private readonly NetworkServer _server;

        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _trayStatusItem;
        private ToolStripMenuItem _trayMuteItem;

        private Panel _statusDot;
        private Label _lblStatusTitle;
        private Label _lblStatusSub;
        private Panel _vuMeterPanel;
        private Button _btnMute;
        private Button _btnDisconnect;

        private Panel _vbBanner;
        private Label _lblVbBanner;
        private Button _btnInstallVb;

        private ComboBox _cmbPrimaryOut;
        private Button _btnRefreshAudio;
        private CheckBox _chkMonitor;
        private ComboBox _cmbMonitorOut;

        private TrackBar _trkGain;
        private Label _lblGainVal;
        private CheckBox _chkNoiseGate;

        private ListBox _lstPaired;
        private Button _btnUnpair;

        private CheckBox _chkAutoStart;
        private CheckBox _chkStartMin;
        private Button _btnFirewall;
        private Label _lblHostInfo;
        private Label _lblActivity;

        private System.Windows.Forms.Timer _uiTimer;
        private List<AudioDeviceInfo> _devices = new List<AudioDeviceInfo>();
        private bool _allowClose = false;
        private bool _suppressEvents = false;

        public MainForm(AppConfig config, AudioEngine audio, NetworkServer server, bool startMinimized)
        {
            _config = config;
            _audio = audio;
            _server = server;

            InitializeUI();
            InitializeTray();

            _server.ConfirmPairHandler = OnConfirmPair;
            _server.StateChanged += () => SafeBeginInvoke(UpdateConnectionUI);
            _server.PairedDevicesChanged += () => SafeBeginInvoke(RefreshPairedList);
            _server.ActivityLogged += (msg) => SafeBeginInvoke(() => { if (_lblActivity != null) _lblActivity.Text = "Activity: " + msg; });

            RefreshAudioDevices();
            RefreshPairedList();
            UpdateConnectionUI();

            if (startMinimized || _config.StartMinimized)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = false;
                Load += (s, e) => Hide();
            }
        }

        private void SafeBeginInvoke(Action act)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(act); } catch { }
        }

        private void InitializeUI()
        {
            Text = "WiFiMic - Wireless Phone Microphone";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(460, 610);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(245, 247, 250);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            Icon = CreateAppIcon(Color.FromArgb(37, 99, 235));

            int x = 16;
            int w = 428;
            int y = 14;

            // --- Connection Status Card ---
            var statusCard = new Panel
            {
                Location = new Point(x, y),
                Size = new Size(w, 128),
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            Controls.Add(statusCard);

            _statusDot = new Panel { Location = new Point(14, 16), Size = new Size(14, 14), BackColor = Color.Gray };
            _statusDot.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.Clear(Color.White);
                using (var b = new SolidBrush(_statusDot.ForeColor))
                    e.Graphics.FillEllipse(b, 0, 0, 13, 13);
            };
            statusCard.Controls.Add(_statusDot);

            _lblStatusTitle = new Label
            {
                Location = new Point(36, 12),
                Size = new Size(270, 22),
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
                Text = "Waiting for paired phone..."
            };
            statusCard.Controls.Add(_lblStatusTitle);

            _lblStatusSub = new Label
            {
                Location = new Point(36, 35),
                Size = new Size(376, 18),
                ForeColor = Color.FromArgb(95, 105, 120),
                Font = new Font("Segoe UI", 8.5f),
                Text = "Auto-connects when paired phone joins same Wi-Fi"
            };
            statusCard.Controls.Add(_lblStatusSub);

            _vuMeterPanel = new Panel
            {
                Location = new Point(14, 62),
                Size = new Size(398, 16),
                BackColor = Color.FromArgb(228, 232, 238)
            };
            _vuMeterPanel.Paint += PaintVuMeter;
            statusCard.Controls.Add(_vuMeterPanel);

            _btnMute = new Button
            {
                Location = new Point(14, 86),
                Size = new Size(125, 30),
                Text = "Mute Mic",
                FlatStyle = FlatStyle.System
            };
            _btnMute.Click += (s, e) => ToggleMute();
            statusCard.Controls.Add(_btnMute);

            _btnDisconnect = new Button
            {
                Location = new Point(147, 86),
                Size = new Size(120, 30),
                Text = "Disconnect",
                Enabled = false,
                FlatStyle = FlatStyle.System
            };
            _btnDisconnect.Click += (s, e) => _server.DisconnectActive();
            statusCard.Controls.Add(_btnDisconnect);

            y += 136;

            // --- VB-CABLE Banner ---
            _vbBanner = new Panel
            {
                Location = new Point(x, y),
                Size = new Size(w, 54),
                BackColor = Color.FromArgb(254, 243, 199),
                BorderStyle = BorderStyle.FixedSingle
            };
            Controls.Add(_vbBanner);

            _lblVbBanner = new Label
            {
                Location = new Point(10, 7),
                Size = new Size(275, 38),
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = Color.FromArgb(120, 53, 15),
                Text = "Virtual Mic driver (VB-CABLE) not found.\nInstall it so Discord/Zoom can hear your phone."
            };
            _vbBanner.Controls.Add(_lblVbBanner);

            _btnInstallVb = new Button
            {
                Location = new Point(292, 11),
                Size = new Size(124, 30),
                Text = "Install VB-CABLE",
                FlatStyle = FlatStyle.System
            };
            _btnInstallVb.Click += (s, e) => InstallVbCableAsync();
            _vbBanner.Controls.Add(_btnInstallVb);

            y += 62;

            // --- Audio Routing Card ---
            var audioCard = new GroupBox
            {
                Location = new Point(x, y),
                Size = new Size(w, 168),
                Text = "Audio Routing & Processing",
                BackColor = Color.White
            };
            Controls.Add(audioCard);

            var lblOut = new Label { Location = new Point(12, 24), Size = new Size(120, 20), Text = "Virtual Mic Output:" };
            audioCard.Controls.Add(lblOut);

            _cmbPrimaryOut = new ComboBox
            {
                Location = new Point(135, 21),
                Size = new Size(206, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbPrimaryOut.SelectedIndexChanged += (s, e) => OnOutputSelectionChanged();
            audioCard.Controls.Add(_cmbPrimaryOut);

            _btnRefreshAudio = new Button
            {
                Location = new Point(347, 20),
                Size = new Size(68, 25),
                Text = "Refresh",
                FlatStyle = FlatStyle.System
            };
            _btnRefreshAudio.Click += (s, e) => RefreshAudioDevices();
            audioCard.Controls.Add(_btnRefreshAudio);

            _chkMonitor = new CheckBox
            {
                Location = new Point(12, 54),
                Size = new Size(122, 22),
                Text = "Listen on Speaker:"
            };
            _chkMonitor.CheckedChanged += (s, e) => OnOutputSelectionChanged();
            audioCard.Controls.Add(_chkMonitor);

            _cmbMonitorOut = new ComboBox
            {
                Location = new Point(135, 52),
                Size = new Size(280, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbMonitorOut.SelectedIndexChanged += (s, e) => OnOutputSelectionChanged();
            audioCard.Controls.Add(_cmbMonitorOut);

            var lblHint = new Label
            {
                Location = new Point(12, 80),
                Size = new Size(404, 18),
                Font = new Font("Segoe UI", 8f),
                ForeColor = Color.FromArgb(75, 85, 99),
                Text = "In Discord/Zoom/Windows Sound: pick \"CABLE Output (VB-Audio Virtual Cable)\" as Mic."
            };
            audioCard.Controls.Add(lblHint);

            var lblGain = new Label { Location = new Point(12, 108), Size = new Size(72, 20), Text = "Mic Gain:" };
            audioCard.Controls.Add(lblGain);

            _trkGain = new TrackBar
            {
                Location = new Point(84, 103),
                Size = new Size(210, 30),
                Minimum = 0,
                Maximum = 250,
                TickFrequency = 50,
                Value = _config.GainPercent
            };
            _trkGain.ValueChanged += (s, e) =>
            {
                _audio.GainPercent = _trkGain.Value;
                _lblGainVal.Text = _trkGain.Value + "%";
                if (!_suppressEvents)
                {
                    _config.GainPercent = _trkGain.Value;
                    ConfigStore.Save(_config);
                }
            };
            audioCard.Controls.Add(_trkGain);

            _lblGainVal = new Label
            {
                Location = new Point(296, 108),
                Size = new Size(46, 20),
                Text = _config.GainPercent + "%"
            };
            audioCard.Controls.Add(_lblGainVal);

            _chkNoiseGate = new CheckBox
            {
                Location = new Point(12, 136),
                Size = new Size(210, 22),
                Text = "Noise Gate (reduce room hum)",
                Checked = _config.NoiseGateEnabled
            };
            _chkNoiseGate.CheckedChanged += (s, e) =>
            {
                _audio.NoiseGateEnabled = _chkNoiseGate.Checked;
                if (!_suppressEvents)
                {
                    _config.NoiseGateEnabled = _chkNoiseGate.Checked;
                    ConfigStore.Save(_config);
                }
            };
            audioCard.Controls.Add(_chkNoiseGate);

            _audio.GainPercent = _config.GainPercent;
            _audio.NoiseGateEnabled = _config.NoiseGateEnabled;

            y += 176;

            // --- Paired Phones ---
            var pairedCard = new GroupBox
            {
                Location = new Point(x, y),
                Size = new Size(w, 105),
                Text = "Paired Phones (Auto-Connect on Wi-Fi)",
                BackColor = Color.White
            };
            Controls.Add(pairedCard);

            _lstPaired = new ListBox
            {
                Location = new Point(12, 22),
                Size = new Size(315, 70),
                BorderStyle = BorderStyle.FixedSingle
            };
            pairedCard.Controls.Add(_lstPaired);

            _btnUnpair = new Button
            {
                Location = new Point(335, 22),
                Size = new Size(80, 30),
                Text = "Unpair",
                FlatStyle = FlatStyle.System
            };
            _btnUnpair.Click += (s, e) =>
            {
                if (_lstPaired.SelectedIndex >= 0 && _lstPaired.SelectedIndex < _config.PairedDevices.Count)
                {
                    var dev = _config.PairedDevices[_lstPaired.SelectedIndex];
                    _server.UnpairDevice(dev.PhoneId);
                }
            };
            pairedCard.Controls.Add(_btnUnpair);

            y += 113;

            // --- Bottom Options ---
            _chkAutoStart = new CheckBox
            {
                Location = new Point(x, y),
                Size = new Size(155, 22),
                Text = "Start with Windows",
                Checked = ConfigStore.IsAutoStartEnabled()
            };
            _chkAutoStart.CheckedChanged += (s, e) =>
            {
                ConfigStore.SetAutoStart(_chkAutoStart.Checked, Application.ExecutablePath);
            };
            Controls.Add(_chkAutoStart);

            _chkStartMin = new CheckBox
            {
                Location = new Point(x + 160, y),
                Size = new Size(145, 22),
                Text = "Start minimized",
                Checked = _config.StartMinimized
            };
            _chkStartMin.CheckedChanged += (s, e) =>
            {
                _config.StartMinimized = _chkStartMin.Checked;
                ConfigStore.Save(_config);
            };
            Controls.Add(_chkStartMin);

            _btnFirewall = new Button
            {
                Location = new Point(x + 312, y - 3),
                Size = new Size(116, 26),
                Text = "Allow Firewall",
                FlatStyle = FlatStyle.System
            };
            _btnFirewall.Click += (s, e) => AddFirewallRules();
            Controls.Add(_btnFirewall);

            y += 28;

            string ipText = NetworkServer.GetPreferredLanIpDisplay();
            _lblHostInfo = new Label
            {
                Location = new Point(x, y),
                Size = new Size(w, 20),
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 64, 175),
                Text = string.Format("PC: {0}  |  {1}", _config.PcName, ipText)
            };
            Controls.Add(_lblHostInfo);

            y += 20;
            _lblActivity = new Label
            {
                Location = new Point(x, y),
                Size = new Size(w, 18),
                Font = new Font("Segoe UI", 8f),
                ForeColor = Color.FromArgb(95, 105, 120),
                Text = "Activity: Listening on UDP 48520/48522 & TCP 48521"
            };
            Controls.Add(_lblActivity);

            int ipRefreshTicks = 0;
            _uiTimer = new System.Windows.Forms.Timer { Interval = 50 };
            _uiTimer.Tick += (s, e) =>
            {
                _vuMeterPanel.Invalidate();
                ipRefreshTicks++;
                if (ipRefreshTicks >= 100)
                {
                    ipRefreshTicks = 0;
                    string curIpText = NetworkServer.GetPreferredLanIpDisplay();
                    string expected = string.Format("PC: {0}  |  {1}", _config.PcName, curIpText);
                    if (_lblHostInfo.Text != expected) _lblHostInfo.Text = expected;
                }
            };
            _uiTimer.Start();

            FormClosing += (s, e) =>
            {
                if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                    ShowInTaskbar = false;
                }
            };
        }

        private void InitializeTray()
        {
            _trayMenu = new ContextMenuStrip();
            _trayStatusItem = new ToolStripMenuItem("Waiting for phone...") { Enabled = false };
            _trayMuteItem = new ToolStripMenuItem("Mute Mic", null, (s, e) => ToggleMute());
            var openItem = new ToolStripMenuItem("Open WiFiMic", null, (s, e) => RestoreFromTray());
            var exitItem = new ToolStripMenuItem("Exit", null, (s, e) =>
            {
                _allowClose = true;
                _trayIcon.Visible = false;
                Application.Exit();
            });

            _trayMenu.Items.Add(_trayStatusItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_trayMuteItem);
            _trayMenu.Items.Add(openItem);
            _trayMenu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Text = "WiFiMic - Waiting",
                Icon = CreateAppIcon(Color.FromArgb(107, 114, 128)),
                ContextMenuStrip = _trayMenu,
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) => RestoreFromTray();
        }

        private void RestoreFromTray()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private bool OnConfirmPair(string phoneId, string phoneName)
        {
            bool result = false;
            var done = new ManualResetEvent(false);
            SafeBeginInvoke(() =>
            {
                bool prevTopMost = TopMost;
                try
                {
                    RestoreFromTray();
                    TopMost = true;
                    BringToFront();
                    Activate();
                    _trayIcon.ShowBalloonTip(5000, "WiFiMic Pairing Request",
                        phoneName + " wants to pair as your microphone.", ToolTipIcon.Info);

                    var dr = MessageBox.Show(this,
                        string.Format("Allow \"{0}\" to pair as your wireless Wi-Fi microphone?\n\nOnce paired, it will connect automatically whenever both devices are on the same Wi-Fi.", phoneName),
                        "WiFiMic Pairing Request",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question);
                    result = (dr == DialogResult.Yes);
                }
                finally
                {
                    TopMost = prevTopMost;
                    done.Set();
                }
            });
            done.WaitOne(42000);
            return result;
        }

        private void ToggleMute()
        {
            _server.PcMuted = !_server.PcMuted;
            UpdateConnectionUI();
        }

        private void UpdateConnectionUI()
        {
            var client = _server.ActiveClient;
            bool muted = _server.PcMuted;
            _btnMute.Text = muted ? "Unmute Mic" : "Mute Mic";
            _trayMuteItem.Text = muted ? "Unmute Mic" : "Mute Mic";

            if (client != null)
            {
                bool remoteMuted = client.RemoteMuted;
                _statusDot.ForeColor = (muted || remoteMuted)
                    ? Color.FromArgb(220, 38, 38)
                    : Color.FromArgb(22, 163, 74);
                _statusDot.Invalidate();

                _lblStatusTitle.Text = "Connected: " + client.PhoneName;
                string battStr = client.BatteryPercent >= 0 ? ("  |  Battery: " + client.BatteryPercent + "%") : "";
                string muteNote = (muted || remoteMuted) ? "  |  MUTED" : "  |  Live 48kHz PCM";
                _lblStatusSub.Text = "IP: " + client.IpAddress + battStr + muteNote;
                _btnDisconnect.Enabled = true;

                _trayStatusItem.Text = "Connected: " + client.PhoneName;
                _trayIcon.Text = "WiFiMic - " + client.PhoneName + (muted ? " (Muted)" : " (Live)");
                _trayIcon.Icon = CreateAppIcon((muted || remoteMuted)
                    ? Color.FromArgb(220, 38, 38)
                    : Color.FromArgb(22, 163, 74));
            }
            else
            {
                _statusDot.ForeColor = Color.FromArgb(156, 163, 175);
                _statusDot.Invalidate();

                _lblStatusTitle.Text = _config.PairedDevices.Count > 0
                    ? "Waiting for paired phone on Wi-Fi..."
                    : "Ready to pair with mobile phone";
                _lblStatusSub.Text = _config.PairedDevices.Count > 0
                    ? "Phone will connect automatically when on the same Wi-Fi"
                    : "Open WiFiMic on your phone once and tap Pair";
                _btnDisconnect.Enabled = false;

                _trayStatusItem.Text = "Waiting for phone...";
                _trayIcon.Text = "WiFiMic - Waiting";
                _trayIcon.Icon = CreateAppIcon(Color.FromArgb(107, 114, 128));
            }
        }

        private void PaintVuMeter(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            int w = _vuMeterPanel.Width;
            int h = _vuMeterPanel.Height;
            g.Clear(Color.FromArgb(228, 232, 238));

            float lvl = _server.ActiveClient != null ? _audio.CurrentLevel : 0f;
            int fillW = (int)(w * Math.Max(0f, Math.Min(1f, lvl)));
            if (fillW > 0)
            {
                Color c = lvl > 0.85f ? Color.FromArgb(239, 68, 68)
                        : lvl > 0.6f ? Color.FromArgb(245, 158, 11)
                        : Color.FromArgb(34, 197, 94);
                using (var b = new SolidBrush(c))
                    g.FillRectangle(b, 0, 0, fillW, h);
            }
        }

        private void RefreshAudioDevices()
        {
            _suppressEvents = true;
            try
            {
                _devices = AudioEngine.GetOutputDevices();
                _cmbPrimaryOut.Items.Clear();
                _cmbMonitorOut.Items.Clear();

                int vbIndex = -1;
                int savedPrimary = -1;
                int savedMonitor = -1;
                int speakerIndex = -1;

                for (int i = 0; i < _devices.Count; i++)
                {
                    var d = _devices[i];
                    _cmbPrimaryOut.Items.Add(d);
                    _cmbMonitorOut.Items.Add(d);

                    if (d.IsVirtualCable && vbIndex < 0) vbIndex = i;
                    if (!d.IsVirtualCable && speakerIndex < 0) speakerIndex = i;
                    if (!string.IsNullOrEmpty(_config.PreferredOutputDevice) &&
                        d.Name.Equals(_config.PreferredOutputDevice, StringComparison.OrdinalIgnoreCase))
                        savedPrimary = i;
                    if (!string.IsNullOrEmpty(_config.MonitorOutputDevice) &&
                        d.Name.Equals(_config.MonitorOutputDevice, StringComparison.OrdinalIgnoreCase))
                        savedMonitor = i;
                }

                if (vbIndex >= 0)
                {
                    _vbBanner.BackColor = Color.FromArgb(220, 252, 231);
                    _lblVbBanner.ForeColor = Color.FromArgb(22, 101, 52);
                    _lblVbBanner.Text = "Virtual Mic Ready: " + _devices[vbIndex].Name + "\nSelect \"CABLE Output\" as Mic in Discord/Zoom/Windows.";
                    _btnInstallVb.Visible = false;
                }
                else
                {
                    _vbBanner.BackColor = Color.FromArgb(254, 243, 199);
                    _lblVbBanner.ForeColor = Color.FromArgb(120, 53, 15);
                    _lblVbBanner.Text = "Virtual Mic driver (VB-CABLE) not found.\nInstall it so PC apps can use your phone as a Mic.";
                    _btnInstallVb.Visible = true;
                }

                if (_devices.Count > 0)
                {
                    int pickPrimary = vbIndex >= 0 ? vbIndex : (savedPrimary >= 0 ? savedPrimary : 0);
                    _cmbPrimaryOut.SelectedIndex = pickPrimary;

                    int pickMon = savedMonitor >= 0 ? savedMonitor : (speakerIndex >= 0 ? speakerIndex : 0);
                    _cmbMonitorOut.SelectedIndex = pickMon;
                }

                _chkMonitor.Checked = _config.MonitorEnabled;
            }
            finally { _suppressEvents = false; }

            OnOutputSelectionChanged();
        }

        private void OnOutputSelectionChanged()
        {
            if (_suppressEvents) return;
            var primary = _cmbPrimaryOut.SelectedItem as AudioDeviceInfo;
            var monitor = _cmbMonitorOut.SelectedItem as AudioDeviceInfo;

            _audio.SetPrimaryDevice(primary != null ? primary.DeviceId : -1);
            _audio.SetMonitorDevice(monitor != null ? monitor.DeviceId : -1, _chkMonitor.Checked);

            _config.PreferredOutputDevice = primary != null ? primary.Name : "";
            _config.MonitorOutputDevice = monitor != null ? monitor.Name : "";
            _config.MonitorEnabled = _chkMonitor.Checked;
            ConfigStore.Save(_config);
        }

        private void RefreshPairedList()
        {
            _lstPaired.Items.Clear();
            foreach (var d in _config.PairedDevices)
            {
                _lstPaired.Items.Add(string.Format("{0}  ({1})", d.PhoneName, d.PhoneId));
            }
            UpdateConnectionUI();
        }

        private void AddFirewallRules()
        {
            try
            {
                string exe = Application.ExecutablePath;
                string args = string.Format(
                    "/c netsh advfirewall firewall delete rule name=\"WiFiMic\" >nul 2>&1 & " +
                    "netsh advfirewall firewall delete rule name=\"WiFiMic-UDP\" >nul 2>&1 & " +
                    "netsh advfirewall firewall delete rule name=\"WiFiMic-TCP\" >nul 2>&1 & " +
                    "netsh advfirewall firewall add rule name=\"WiFiMic\" dir=in action=allow program=\"{0}\" enable=yes profile=any & " +
                    "netsh advfirewall firewall add rule name=\"WiFiMic-UDP\" dir=in action=allow protocol=UDP localport=48520,48522 enable=yes profile=any & " +
                    "netsh advfirewall firewall add rule name=\"WiFiMic-TCP\" dir=in action=allow protocol=TCP localport=48521 enable=yes profile=any",
                    exe);
                var psi = new ProcessStartInfo("cmd.exe", args)
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                var p = Process.Start(psi);
                if (p != null) p.WaitForExit(10000);
                MessageBox.Show(this, "Windows Firewall rules added for WiFiMic (UDP 48520, 48522 & TCP 48521).", "Firewall Updated", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not update firewall: " + ex.Message, "WiFiMic", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void InstallVbCableAsync()
        {
            _btnInstallVb.Enabled = false;
            _btnInstallVb.Text = "Downloading...";
            new Thread(() =>
            {
                try
                {
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                    using (var wc = new WebClient())
                    {
                        wc.Headers.Add("User-Agent", "Mozilla/5.0");
                        string html = wc.DownloadString("https://vb-audio.com/Cable/");
                        var m = Regex.Match(html, @"https?://[^\s""']+VBCABLE_Driver_Pack\d+\.zip", RegexOptions.IgnoreCase);
                        if (!m.Success)
                        {
                            var mRel = Regex.Match(html, @"Download_CABLE/VBCABLE_Driver_Pack\d+\.zip", RegexOptions.IgnoreCase);
                            if (!mRel.Success) throw new Exception("Download link not found on VB-Audio page.");
                        }
                        string zipUrl = m.Success ? m.Value : ("https://download.vb-audio.com/" + Regex.Match(html, @"Download_CABLE/VBCABLE_Driver_Pack\d+\.zip", RegexOptions.IgnoreCase).Value);

                        string tempDir = Path.Combine(Path.GetTempPath(), "WiFiMic_VBCable");
                        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                        Directory.CreateDirectory(tempDir);
                        string zipPath = Path.Combine(tempDir, "vbcable.zip");
                        wc.DownloadFile(zipUrl, zipPath);
                        ZipFile.ExtractToDirectory(zipPath, tempDir);

                        string setupExe = Path.Combine(tempDir, Environment.Is64BitOperatingSystem ? "VBCABLE_Setup_x64.exe" : "VBCABLE_Setup.exe");
                        if (!File.Exists(setupExe)) throw new Exception("VBCABLE_Setup executable not found in archive.");

                        var p = Process.Start(new ProcessStartInfo(setupExe)
                        {
                            Verb = "runas",
                            UseShellExecute = true,
                            WorkingDirectory = tempDir
                        });
                        if (p != null) p.WaitForExit();
                    }

                    SafeBeginInvoke(() =>
                    {
                        _btnInstallVb.Enabled = true;
                        _btnInstallVb.Text = "Install VB-CABLE";
                        RefreshAudioDevices();
                    });
                }
                catch
                {
                    SafeBeginInvoke(() =>
                    {
                        _btnInstallVb.Enabled = true;
                        _btnInstallVb.Text = "Install VB-CABLE";
                        var dr = MessageBox.Show(this,
                            "Automatic download could not complete. Open the official VB-CABLE download page in your browser?",
                            "VB-CABLE Setup",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Information);
                        if (dr == DialogResult.Yes)
                        {
                            Process.Start("https://vb-audio.com/Cable/");
                        }
                    });
                }
            }) { IsBackground = true }.Start();
        }

        private static Icon CreateAppIcon(Color color)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(color))
                    g.FillEllipse(bg, 1, 1, 30, 30);
                using (var pen = new Pen(Color.White, 2.4f))
                using (var white = new SolidBrush(Color.White))
                {
                    g.FillRectangle(white, 13, 7, 6, 11);
                    g.FillEllipse(white, 13, 5, 6, 5);
                    g.FillEllipse(white, 13, 15, 6, 5);
                    g.DrawArc(pen, 10, 11, 12, 11, 0, 180);
                    g.DrawLine(pen, 16, 22, 16, 26);
                    g.DrawLine(pen, 12, 26, 20, 26);
                }
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }
    }
}
