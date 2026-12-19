using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace DwsImageSync.Monitor
{
    /// <summary>
    /// Monitor window for DwsImageSync. Reads dbo.DWS_IMAGE_SYNC and the daily log; it does not
    /// process images, so it can be opened and closed at any time while the task/service works.
    /// Usage: DwsImageSync.Monitor.exe [--config path\appsettings.json]
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            using (var single = new Mutex(true, @"Local\DwsImageSync.Monitor", out bool first))
            {
                if (!first)
                {
                    MessageBox.Show("Cửa sổ theo dõi DwsImageSync đang mở.", "DwsImageSync Monitor",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }

                string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "--config", StringComparison.OrdinalIgnoreCase))
                        configPath = Path.GetFullPath(args[i + 1]);
                }

                AppSettings settings;
                try
                {
                    settings = AppSettings.Load(configPath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Không đọc được cấu hình " + configPath + Environment.NewLine + Environment.NewLine + ex.Message,
                        "DwsImageSync Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }

                Application.Run(new MonitorForm(settings, configPath));
                return 0;
            }
        }
    }
}
