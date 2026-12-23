using System;
using System.Threading;
using System.Windows.Forms;

namespace WiFiMic
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\WiFiMicSingleInstanceMutex", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("WiFiMic is already running in your system tray.", "WiFiMic",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                bool startMin = false;
                foreach (var a in args)
                {
                    if (string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase))
                        startMin = true;
                }

                AppConfig config = ConfigStore.Load();
                using (var audio = new AudioEngine())
                using (var server = new NetworkServer(config, audio))
                {
                    server.Start();
                    using (var form = new MainForm(config, audio, server, startMin))
                    {
                        Application.Run(form);
                    }
                }
            }
        }
    }
}
