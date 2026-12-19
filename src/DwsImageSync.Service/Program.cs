using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace DwsImageSync.Service
{
    internal static class Program
    {
        private const string Usage = @"DwsImageSync - upload DWS images from WCS-FTP-DWS to S3, then delete them locally.

Usage: DwsImageSync.exe <command> [--config <appsettings.json>]

  console [--run-for <sec>]    Run in this window until Ctrl+C (same work as the service),
                               or stop by itself after <sec> seconds (scripted tests).
  check                        Test appsettings, image folder, SQL table and S3 access. Changes nothing.
  set-secret --from-file <f>   Save the S3 key from Viettel's SecretKey.txt (encrypted for this machine).
  set-secret                   Same, typing Access Key and Secret Key.
  dry-run [options]            Parse and match images and write a CSV report. No SQL writes, no upload, no delete.
      --from yyyy-MM-dd --to yyyy-MM-dd   Only these FTP day folders.
      --limit N                           Stop after N files.
      --no-db                             Skip the WCS lookup (only names and image checks).
      --report <file.csv>                 Report path (default: dry-run-<time>.csv next to the exe).

Without a command and started by Windows, it runs as the DwsImageSync service.
Install: scripts\Install-Service.ps1 (as Administrator).";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            string command = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;
            string value = Option(args, "--config");
            if (value != null) configPath = Path.GetFullPath(value);

            if (command.Length == 0 && !Environment.UserInteractive)
            {
                ServiceBase.Run(new ImageSyncService(() => Runtime.Create(configPath, false)));
                return 0;
            }

            try
            {
                switch (command)
                {
                    case "console":
                        return RunConsole(configPath, Option(args, "--run-for"));
                    case "check":
                        return Check(configPath);
                    case "set-secret":
                        return SetSecret(configPath, Option(args, "--from-file"));
                    case "dry-run":
                        return RunDry(configPath, args);
                    default:
                        Console.WriteLine(Usage);
                        return command.Length == 0 || command == "help" || command == "--help" || command == "-h" ? 0 : 2;
                }
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("ERROR: " + ex.Message);
                Console.ResetColor();
                return 1;
            }
        }

        private static int RunConsole(string configPath, string runFor)
        {
            int seconds = 0;
            if (runFor != null && (!int.TryParse(runFor, out seconds) || seconds < 1))
                throw new ArgumentException("--run-for needs a number of seconds >= 1.");
            using (var done = new ManualResetEventSlim())
            using (Runtime runtime = Runtime.Create(configPath, true))
            {
                Console.CancelKeyPress += (s, e) =>
                {
                    e.Cancel = true;
                    done.Set();
                };
                runtime.Engine.Start();
                Console.WriteLine(seconds > 0 ? "Running for " + seconds + " s (Ctrl+C stops earlier)." : "Running. Press Ctrl+C to stop.");
                if (seconds > 0) done.Wait(TimeSpan.FromSeconds(seconds));
                else done.Wait();
                runtime.Engine.Stop(TimeSpan.FromSeconds(45));
            }
            return 0;
        }

        private static int Check(string configPath)
        {
            bool ok = true;
            AppSettings settings = AppSettings.Load(configPath);
            Pass("appsettings.json: " + configPath);

            if (Directory.Exists(settings.ImageRoot))
            {
                var folders = ImageFolder.ListDayFolders(settings.ImageRoot);
                Pass("Image folder: " + settings.ImageRoot + " (" + folders.Count + " day folders)");
                foreach (string ip in folders.ConvertAll(f => f.DwsIp).Distinct())
                {
                    DeviceSettings device = settings.DeviceFor(ip);
                    if (settings.Devices.ContainsKey(ip)) Pass("  DWS " + ip + " -> " + device.Name);
                    else Warn("  DWS " + ip + " is not in Devices; S3 folder will be " + device.Name);
                }
            }
            else
            {
                ok = Fail("Image folder not found: " + settings.ImageRoot);
            }

            try
            {
                new SyncRepository(settings.ConnectionString).VerifySchema();
                Pass("SQL: WCS tables and dbo.DWS_IMAGE_SYNC found");
            }
            catch (Exception ex)
            {
                ok = Fail("SQL: " + ex.Message);
            }

            try
            {
                string keySource;
                S3Credentials credentials = SecretStore.Resolve(settings, out keySource);
                Pass("S3 key from " + keySource);
                using (var store = new S3ObjectStore(settings.S3, credentials))
                {
                    store.CheckAccess(CancellationToken.None);
                }
                Pass("S3: bucket '" + settings.S3.Bucket + "' reachable at " + settings.S3.ServiceUrl);
                Pass("  Links will look like " + ObjectKeyBuilder.Url(settings.S3.LinkBase(), "DWSA1/2026/12/18/123456_BARCODE_20261218005828.jpg"));
            }
            catch (Exception ex)
            {
                ok = Fail("S3: " + ex.Message);
            }

            if (!settings.Wms.IsMeasurement)
            {
                Warn("WMS: Mode None, nothing is sent to WSS");
            }
            else
            {
                // Only opens a TCP connection: a test POST would create a measurement in WSS.
                var uri = new Uri(settings.Wms.Url);
                try
                {
                    using (var client = new System.Net.Sockets.TcpClient())
                    {
                        if (!client.ConnectAsync(uri.Host, uri.Port).Wait(TimeSpan.FromSeconds(settings.Wms.TimeoutSeconds)))
                            throw new System.TimeoutException("no answer within " + settings.Wms.TimeoutSeconds + " s");
                    }
                    Pass("WMS: " + uri.Host + ":" + uri.Port + " reachable (API " + settings.Wms.Url + ", nothing posted)");
                }
                catch (Exception ex)
                {
                    ok = Fail("WMS: cannot connect to " + uri.Host + ":" + uri.Port + ": " + (ex.GetBaseException().Message));
                }
            }

            Console.WriteLine(ok ? "All checks passed." : "Some checks failed.");
            return ok ? 0 : 1;
        }

        private static int SetSecret(string configPath, string fromFile)
        {
            AppSettings settings = AppSettings.Load(configPath);
            S3Credentials credentials;
            if (!string.IsNullOrWhiteSpace(fromFile))
            {
                string endpoint;
                credentials = SecretStore.FromViettelFile(fromFile, out endpoint);
                if (!string.IsNullOrWhiteSpace(endpoint) &&
                    !string.Equals(endpoint.TrimEnd('/'), settings.S3.ServiceUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    Warn("Endpoint in the file (" + endpoint + ") differs from S3.ServiceUrl (" + settings.S3.ServiceUrl + ").");
            }
            else
            {
                Console.Write("Access Key ID: ");
                string access = Console.ReadLine();
                Console.Write("Secret Access Key: ");
                credentials = new S3Credentials { AccessKey = (access ?? string.Empty).Trim(), SecretKey = ReadHidden().Trim() };
            }

            string path = settings.ResolvePath(settings.S3.SecretFile);
            SecretStore.Save(path, credentials);
            Pass("Saved encrypted S3 key to " + path + " (readable only on this machine).");
            Console.WriteLine("You can now delete the downloaded SecretKey.txt. Run 'DwsImageSync.exe check' to test access.");
            return 0;
        }

        private static int RunDry(string configPath, string[] args)
        {
            AppSettings settings = AppSettings.Load(configPath);
            var options = new DryRunOptions
            {
                From = DateOption(args, "--from"),
                To = DateOption(args, "--to"),
                ReportPath = Option(args, "--report"),
                NoDatabase = HasFlag(args, "--no-db")
            };
            string limit = Option(args, "--limit");
            if (limit != null) options.Limit = int.Parse(limit, CultureInfo.InvariantCulture);

            Console.WriteLine("Dry run: nothing is written to SQL, uploaded or deleted.");
            DryRunResult result = DryRun.Run(settings, new SqlTrackLookup(settings.ConnectionString), options, new ConsoleLog());
            Console.Write(DryRun.Describe(result));
            Console.WriteLine("Report: " + options.ReportPath);
            return 0;
        }

        private static string Option(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        private static bool HasFlag(string[] args, string name)
        {
            return Array.Exists(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        }

        private static DateTime? DateOption(string[] args, string name)
        {
            string text = Option(args, name);
            if (text == null) return null;
            return DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private static string ReadHidden()
        {
            var sb = new StringBuilder();
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0) sb.Length--;
                    continue;
                }
                sb.Append(key.KeyChar);
            }
            Console.WriteLine();
            return sb.ToString();
        }

        private static void Pass(string text) { Write(ConsoleColor.Green, "[OK]   " + text); }
        private static void Warn(string text) { Write(ConsoleColor.Yellow, "[WARN] " + text); }
        private static bool Fail(string text) { Write(ConsoleColor.Red, "[FAIL] " + text); return false; }

        private static void Write(ConsoleColor color, string text)
        {
            Console.ForegroundColor = color;
            Console.WriteLine(text);
            Console.ResetColor();
        }
    }
}
