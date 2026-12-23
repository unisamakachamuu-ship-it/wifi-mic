using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace WiFiMic
{
    public class PairedDevice
    {
        public string PhoneId { get; set; }
        public string PhoneName { get; set; }
        public string Token { get; set; }
        public DateTime PairedAt { get; set; }
    }

    public class AppConfig
    {
        public string PcId { get; set; }
        public string PcName { get; set; }
        public string PreferredOutputDevice { get; set; }
        public string MonitorOutputDevice { get; set; }
        public bool MonitorEnabled { get; set; }
        public int GainPercent { get; set; }
        public bool NoiseGateEnabled { get; set; }
        public bool StartMinimized { get; set; }
        public List<PairedDevice> PairedDevices { get; set; }

        public AppConfig()
        {
            PairedDevices = new List<PairedDevice>();
            GainPercent = 100;
        }
    }

    public static class ConfigStore
    {
        private static readonly string AppDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WiFiMic");

        private static readonly string ConfigPath = Path.Combine(AppDir, "config.txt");
        private static readonly string PairedPath = Path.Combine(AppDir, "paired.txt");
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "WiFiMic";

        public static AppConfig Load()
        {
            Directory.CreateDirectory(AppDir);
            var cfg = new AppConfig
            {
                PcId = Guid.NewGuid().ToString("N").Substring(0, 16),
                PcName = Sanitize(Environment.MachineName),
                PreferredOutputDevice = "",
                MonitorOutputDevice = "",
                MonitorEnabled = false,
                GainPercent = 100,
                NoiseGateEnabled = false,
                StartMinimized = false
            };

            if (File.Exists(ConfigPath))
            {
                foreach (var line in File.ReadAllLines(ConfigPath, Encoding.UTF8))
                {
                    int idx = line.IndexOf('=');
                    if (idx <= 0) continue;
                    string k = line.Substring(0, idx).Trim();
                    string v = line.Substring(idx + 1).Trim();
                    switch (k)
                    {
                        case "PcId": if (!string.IsNullOrEmpty(v)) cfg.PcId = v; break;
                        case "PcName": if (!string.IsNullOrEmpty(v)) cfg.PcName = Sanitize(v); break;
                        case "PreferredOutputDevice": cfg.PreferredOutputDevice = v; break;
                        case "MonitorOutputDevice": cfg.MonitorOutputDevice = v; break;
                        case "MonitorEnabled": bool mon; bool.TryParse(v, out mon); cfg.MonitorEnabled = mon; break;
                        case "GainPercent": int g; if (int.TryParse(v, out g)) cfg.GainPercent = Math.Max(0, Math.Min(250, g)); break;
                        case "NoiseGateEnabled": bool ng; bool.TryParse(v, out ng); cfg.NoiseGateEnabled = ng; break;
                        case "StartMinimized": bool sm; bool.TryParse(v, out sm); cfg.StartMinimized = sm; break;
                    }
                }
            }

            if (File.Exists(PairedPath))
            {
                foreach (var line in File.ReadAllLines(PairedPath, Encoding.UTF8))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 3 && !string.IsNullOrEmpty(parts[0]) && !string.IsNullOrEmpty(parts[2]))
                    {
                        DateTime dt = DateTime.UtcNow;
                        if (parts.Length >= 4) DateTime.TryParse(parts[3], out dt);
                        cfg.PairedDevices.Add(new PairedDevice
                        {
                            PhoneId = parts[0],
                            PhoneName = Sanitize(parts[1]),
                            Token = parts[2],
                            PairedAt = dt
                        });
                    }
                }
            }

            Save(cfg);
            return cfg;
        }

        public static void Save(AppConfig cfg)
        {
            Directory.CreateDirectory(AppDir);
            var sb = new StringBuilder();
            sb.AppendLine("PcId=" + cfg.PcId);
            sb.AppendLine("PcName=" + Sanitize(cfg.PcName));
            sb.AppendLine("PreferredOutputDevice=" + (cfg.PreferredOutputDevice ?? ""));
            sb.AppendLine("MonitorOutputDevice=" + (cfg.MonitorOutputDevice ?? ""));
            sb.AppendLine("MonitorEnabled=" + cfg.MonitorEnabled);
            sb.AppendLine("GainPercent=" + cfg.GainPercent);
            sb.AppendLine("NoiseGateEnabled=" + cfg.NoiseGateEnabled);
            sb.AppendLine("StartMinimized=" + cfg.StartMinimized);
            File.WriteAllText(ConfigPath, sb.ToString(), Encoding.UTF8);

            var psb = new StringBuilder();
            foreach (var d in cfg.PairedDevices)
            {
                psb.AppendLine(string.Join("\t",
                    Sanitize(d.PhoneId),
                    Sanitize(d.PhoneName),
                    Sanitize(d.Token),
                    d.PairedAt.ToString("o")));
            }
            File.WriteAllText(PairedPath, psb.ToString(), Encoding.UTF8);
        }

        public static string GenerateToken()
        {
            byte[] buf = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(buf);
            }
            var sb = new StringBuilder(32);
            foreach (byte b in buf) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "Unknown";
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    return key != null && key.GetValue(RunValueName) != null;
                }
            }
            catch { return false; }
        }

        public static void SetAutoStart(bool enabled, string exePath)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null) return;
                    if (enabled)
                        key.SetValue(RunValueName, "\"" + exePath + "\" --minimized");
                    else
                        key.DeleteValue(RunValueName, false);
                }
            }
            catch { }
        }
    }
}
