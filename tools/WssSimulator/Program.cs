using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace DwsImageSync.WssSimulator
{
    internal static class Program
    {
        private const string Usage = @"WSS simulator for DWS-ImageSync tests (local only).

Usage: WssSimulator.exe <command> [--config wss-sim.json]

  serve                          Run the fake WSS until Ctrl+C:
                                   GET  /wss/api/v1/chute/parcel/destination  (API-1, chute lookup)
                                   POST /wss/api/v1/parcel/measurement        (API-2, measurement + image links)
                                   GET  /health, /stats
  setup-db --connection <cs> [--recreate] [--sync-sql <file>]
                                 Create a test WCS database (name must contain SIM or TEST) with the real
                                 WCS_TRACK / WCS_TRACK_HIS / WCS_PARCEL_FRAME layout, then run <file>
                                 (sql/01_DWS_IMAGE_SYNC.sql).
  seed --connection <cs> --images <root> [--wss http://127.0.0.1:9800]
                                 Act as WCS for every image under <root>\<IP>\<yyyy-MM-dd>: ask API-1 with all
                                 codes joined by '|', write WCS_TRACK + WCS_PARCEL_FRAME like WCS does.";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string command = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            string configPath = Option(args, "--config") ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wss-sim.json");
            try
            {
                switch (command)
                {
                    case "serve":
                        return Serve(SimConfig.Load(configPath));
                    case "setup-db":
                        TestDatabase.Setup(Required(args, "--connection"), Flag(args, "--recreate"), Option(args, "--sync-sql"));
                        return 0;
                    case "seed":
                    {
                        SimConfig config = SimConfig.Load(configPath);
                        string wss = Option(args, "--wss") ?? "http://" + config.Bind + ":" + config.Port;
                        new WcsSeeder(config, Required(args, "--connection"), wss).Run(Required(args, "--images"));
                        return 0;
                    }
                    default:
                        Console.WriteLine(Usage);
                        return command.Length == 0 || command == "help" ? 0 : 2;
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

        private static int Serve(SimConfig config)
        {
            var service = new WssService(config);
            using (var done = new ManualResetEventSlim())
            using (var server = new MiniHttpServer(IPAddress.Parse(config.Bind), config.Port, service.Handle))
            {
                Console.CancelKeyPress += (s, e) =>
                {
                    e.Cancel = true;
                    done.Set();
                };
                server.Start();
                Console.WriteLine("WSS simulator on http://" + config.Bind + ":" + config.Port +
                                  " | API-2 mode " + config.Api2Mode + " | data in " + Path.GetDirectoryName(config.DataPath("x")));
                Console.WriteLine("Press Ctrl+C to stop.");
                done.Wait();
            }
            return 0;
        }

        private static string Option(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        private static string Required(string[] args, string name)
        {
            string value = Option(args, name);
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException(name + " is required.");
            return value;
        }

        private static bool Flag(string[] args, string name)
        {
            foreach (string arg in args)
                if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
