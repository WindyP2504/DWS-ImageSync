using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace DwsImageSync.WssSimulator
{
    internal sealed class SimConfig
    {
        public string Bind { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 9800;
        /// <summary>API-1 decisions and API-2 bodies are appended here (JSON lines).</summary>
        public string DataFolder { get; set; } = "sim-data";

        /// <summary>Barcode → way rules, checked in order for every scanned code.</summary>
        public List<RouteRule> Routes { get; set; } = new List<RouteRule>();
        /// <summary>Way returned when no scanned code has a chute ("-1": WCS sends the parcel to POS 99).</summary>
        public string NoRouteWay { get; set; } = "-1";
        /// <summary>Which code WSS keeps when none has a chute: First or Last of the query.</summary>
        public string NoRouteBarcode { get; set; } = "Last";

        /// <summary>API-2 answer: Ok, Flag0, Http500 or Timeout (to test DwsImageSync retries).</summary>
        public string Api2Mode { get; set; } = "Ok";
        /// <summary>Answer flag 0 when parcel_code is not a code API-1 returned.</summary>
        public bool RejectUnknownParcel { get; set; }

        public SeedSettings Seed { get; set; } = new SeedSettings();

        [JsonIgnore]
        public string BaseDirectory { get; set; }

        public static SimConfig Load(string path)
        {
            string full = Path.GetFullPath(path);
            var config = JsonConvert.DeserializeObject<SimConfig>(File.ReadAllText(full),
                             new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace })
                         ?? new SimConfig();
            config.BaseDirectory = Path.GetDirectoryName(full);
            config.Routes = config.Routes ?? new List<RouteRule>();
            config.Seed = config.Seed ?? new SeedSettings();
            foreach (RouteRule rule in config.Routes) rule.Compile();
            return config;
        }

        public string DataPath(string fileName)
        {
            string folder = Path.IsPathRooted(DataFolder) ? DataFolder : Path.Combine(BaseDirectory, DataFolder);
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, fileName);
        }
    }

    internal sealed class RouteRule
    {
        private Regex regex;
        public string Pattern { get; set; }
        public string Way { get; set; }

        public void Compile()
        {
            regex = new Regex(Pattern ?? "^$", RegexOptions.CultureInvariant);
        }

        public bool IsMatch(string barcode)
        {
            return regex.IsMatch(barcode ?? "");
        }
    }

    internal sealed class SeedSettings
    {
        /// <summary>DWS folder IP → PLC branch the parcel came through.</summary>
        public Dictionary<string, SeedDevice> Devices { get; set; } = new Dictionary<string, SeedDevice>();
        public string DbDeviceType { get; set; } = "IN";
        public string ApiDeviceType { get; set; } = "2";
        public string ScannerType { get; set; } = "1";
        public string DwsCode { get; set; } = "SND100";
        public string PlanCode { get; set; } = "SIM_PLAN";
        /// <summary>WCS_TRACK.CREATE_TIME = time in the image name + this (real samples: ~23 s).</summary>
        public int QueryDelaySeconds { get; set; } = 23;
        public List<string> NoReadCodes { get; set; } = new List<string> { "NOREAD", "NO_READ", "UNKNOWN", "UNREAD" };
        /// <summary>Stand-in for WCS_PLAN_CONFIG: way → PLC position. Ways not listed are "no chute" (POS 99).</summary>
        public Dictionary<string, int> WayToPosition { get; set; } = new Dictionary<string, int>();
    }

    internal sealed class SeedDevice
    {
        public string DeviceCode { get; set; } = "A1";
        public int WssDeviceId { get; set; } = 1;
    }
}
