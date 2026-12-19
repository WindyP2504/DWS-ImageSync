using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace DwsImageSync
{
    public sealed class AppSettings
    {
        public string ImageRoot { get; set; }
        public string ConnectionString { get; set; }
        public S3Settings S3 { get; set; } = new S3Settings();
        public Dictionary<string, DeviceSettings> Devices { get; set; } = new Dictionary<string, DeviceSettings>();
        public ScanSettings Scan { get; set; } = new ScanSettings();
        public MatchSettings Matching { get; set; } = new MatchSettings();
        public UploadSettings Upload { get; set; } = new UploadSettings();
        public CleanupSettings Cleanup { get; set; } = new CleanupSettings();
        public WmsSettings Wms { get; set; } = new WmsSettings();
        public MeasurementSettings Measurement { get; set; } = new MeasurementSettings();
        public ArchiveSettings Archive { get; set; } = new ArchiveSettings();
        public LogSettings Log { get; set; } = new LogSettings();

        /// <summary>Folder of the loaded settings file; relative paths resolve from here.</summary>
        [JsonIgnore]
        public string BaseDirectory { get; set; } = AppDomain.CurrentDomain.BaseDirectory;

        public static AppSettings Load(string path)
        {
            string fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("Settings file not found: " + fullPath, fullPath);

            AppSettings settings = JsonConvert.DeserializeObject<AppSettings>(
                File.ReadAllText(fullPath),
                new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace })
                ?? throw new InvalidOperationException("Settings file is empty: " + fullPath);
            settings.BaseDirectory = Path.GetDirectoryName(fullPath);
            settings.Normalize();
            settings.Validate();
            return settings;
        }

        public string ResolvePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return BaseDirectory;
            return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(BaseDirectory, path));
        }

        /// <summary>Device settings for an FTP folder (DWS IP). Unknown IPs get a name derived from the IP.</summary>
        public DeviceSettings DeviceFor(string dwsIp)
        {
            DeviceSettings device;
            if (Devices != null && Devices.TryGetValue(dwsIp ?? string.Empty, out device) && device != null)
            {
                if (string.IsNullOrWhiteSpace(device.Name)) device.Name = DefaultDeviceName(dwsIp);
                return device;
            }
            return new DeviceSettings { Name = DefaultDeviceName(dwsIp) };
        }

        private static string DefaultDeviceName(string dwsIp)
        {
            return "IP-" + ObjectKeyBuilder.Sanitize((dwsIp ?? "unknown").Replace('.', '-').Replace(':', '-'));
        }

        public void Normalize()
        {
            S3 = S3 ?? new S3Settings();
            Scan = Scan ?? new ScanSettings();
            Matching = Matching ?? new MatchSettings();
            Upload = Upload ?? new UploadSettings();
            Cleanup = Cleanup ?? new CleanupSettings();
            Wms = Wms ?? new WmsSettings();
            Wms.Headers = Wms.Headers ?? new Dictionary<string, string>();
            Wms.SkipBarcodes = Wms.SkipBarcodes ?? new List<string>();
            if (string.IsNullOrWhiteSpace(Wms.MeasurementTime)) Wms.MeasurementTime = "TrackCreateTime";
            Measurement = Measurement ?? new MeasurementSettings();
            Archive = Archive ?? new ArchiveSettings();
            Log = Log ?? new LogSettings();
            Devices = new Dictionary<string, DeviceSettings>(
                Devices ?? new Dictionary<string, DeviceSettings>(), StringComparer.OrdinalIgnoreCase);
            if (Scan.Extensions == null || Scan.Extensions.Count == 0)
                Scan.Extensions = new List<string> { ".jpg", ".jpeg", ".png" };
            Scan.Extensions = Scan.Extensions
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.StartsWith(".", StringComparison.Ordinal) ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
                .Distinct()
                .ToList();
        }

        public void Validate()
        {
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(ImageRoot)) errors.Add("ImageRoot is required.");
            if (string.IsNullOrWhiteSpace(ConnectionString)) errors.Add("ConnectionString is required.");
            if (string.IsNullOrWhiteSpace(S3.ServiceUrl)) errors.Add("S3.ServiceUrl is required.");
            else if (!Uri.IsWellFormedUriString(S3.ServiceUrl, UriKind.Absolute)) errors.Add("S3.ServiceUrl must be an absolute URL, e.g. https://s3-north1.viettelidc.com.vn");
            if (string.IsNullOrWhiteSpace(S3.Bucket)) errors.Add("S3.Bucket is required.");
            if (!string.IsNullOrWhiteSpace(S3.ObjectAcl) && S3.ObjectAcl != "private" && S3.ObjectAcl != "public-read")
                errors.Add("S3.ObjectAcl must be empty, \"private\" or \"public-read\".");
            if (S3.TimeoutSeconds < 10) errors.Add("S3.TimeoutSeconds must be >= 10.");
            if (string.IsNullOrWhiteSpace(S3.AccessKey) != string.IsNullOrWhiteSpace(S3.SecretKey))
                errors.Add("S3.AccessKey and S3.SecretKey must both be filled in, or both left empty to use S3.SecretFile.");
            if (Scan.IntervalSeconds < 1) errors.Add("Scan.IntervalSeconds must be >= 1.");
            if (Scan.BackfillScanIntervalSeconds < 1) errors.Add("Scan.BackfillScanIntervalSeconds must be >= 1.");
            if (Scan.MinFileAgeSeconds < 0) errors.Add("Scan.MinFileAgeSeconds must be >= 0.");
            if (Scan.RealtimeMaxAgeHours <= 0) errors.Add("Scan.RealtimeMaxAgeHours must be > 0.");
            if (Matching.WindowSeconds < 1) errors.Add("Matching.WindowSeconds must be >= 1.");
            if (Matching.RetryIntervalSeconds < 1) errors.Add("Matching.RetryIntervalSeconds must be >= 1.");
            if (Upload.RealtimeWorkers < 1) errors.Add("Upload.RealtimeWorkers must be >= 1.");
            if (Upload.BackfillWorkers < 0) errors.Add("Upload.BackfillWorkers must be >= 0 (0 disables backfill uploads).");
            if (Upload.BackfillMaxMBps < 0) errors.Add("Upload.BackfillMaxMBps must be >= 0 (0 = unlimited).");
            if (Upload.BackfillMaxPending < 1) errors.Add("Upload.BackfillMaxPending must be >= 1.");
            if (Upload.MaxRetries < 1) errors.Add("Upload.MaxRetries must be >= 1.");
            TimeWindow window;
            if (!TimeWindow.TryParse(Upload.BackfillWindow, out window))
                errors.Add("Upload.BackfillWindow must be empty or HH:mm-HH:mm, e.g. 22:00-06:00.");
            DateTime from;
            if (!string.IsNullOrWhiteSpace(Upload.BackfillFromDate) &&
                !DateTime.TryParseExact(Upload.BackfillFromDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out from))
                errors.Add("Upload.BackfillFromDate must be empty or yyyy-MM-dd.");
            if (Wms.IsMeasurement)
            {
                Uri wmsUri;
                if (!Uri.TryCreate(Wms.Url ?? string.Empty, UriKind.Absolute, out wmsUri) ||
                    (wmsUri.Scheme != Uri.UriSchemeHttp && wmsUri.Scheme != Uri.UriSchemeHttps))
                    errors.Add("Wms.Url must be an absolute http(s) URL when Wms.Mode is \"Measurement\".");
            }
            else if (!string.Equals(Wms.Mode, "None", StringComparison.OrdinalIgnoreCase))
                errors.Add("Wms.Mode must be \"None\" or \"Measurement\".");
            if (Wms.TimeoutSeconds < 1) errors.Add("Wms.TimeoutSeconds must be >= 1.");
            if (Wms.MaxRetries < 1) errors.Add("Wms.MaxRetries must be >= 1.");
            if (!string.Equals(Wms.MeasurementTime, "TrackCreateTime", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(Wms.MeasurementTime, "ImageCaptureTime", StringComparison.OrdinalIgnoreCase))
                errors.Add("Wms.MeasurementTime must be \"TrackCreateTime\" or \"ImageCaptureTime\".");
            // Each DWS needs its own S3 folder: two devices can send the same file name.
            foreach (var group in Devices.Where(d => d.Value != null && !string.IsNullOrWhiteSpace(d.Value.Name))
                         .GroupBy(d => ObjectKeyBuilder.Sanitize(d.Value.Name.Trim()), StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Count() > 1))
                errors.Add("Devices: name \"" + group.Key + "\" is used by " + string.Join(", ", group.Select(d => d.Key)) +
                           "; give each DWS IP its own Name (e.g. DWSA1, DWSA2).");
            if (Archive.StaleTrackHours < 0) errors.Add("Archive.StaleTrackHours must be >= 0 (0 disables the fallback).");
            if (Archive.BatchSize < 1 || Archive.BatchSize > 1000) errors.Add("Archive.BatchSize must be 1..1000.");
            if (Archive.IntervalSeconds < 5) errors.Add("Archive.IntervalSeconds must be >= 5.");
            if (Archive.UnsentGraceSeconds < 0) errors.Add("Archive.UnsentGraceSeconds must be >= 0.");
            if (Log.RetentionDays < 1) errors.Add("Log.RetentionDays must be >= 1.");
            if (Log.SummaryIntervalSeconds < 5) errors.Add("Log.SummaryIntervalSeconds must be >= 5.");

            if (errors.Count > 0)
                throw new InvalidOperationException("Invalid appsettings.json:" + Environment.NewLine + " - " +
                                                    string.Join(Environment.NewLine + " - ", errors));
        }

        public DateTime? BackfillFromDate()
        {
            if (string.IsNullOrWhiteSpace(Upload.BackfillFromDate)) return null;
            return DateTime.ParseExact(Upload.BackfillFromDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    public sealed class S3Settings
    {
        public string ServiceUrl { get; set; }
        public string Bucket { get; set; }
        /// <summary>Optional prefix for every object key, e.g. "kv2/".</summary>
        public string KeyPrefix { get; set; } = "";
        /// <summary>Base of the links saved/sent to WMS. Empty = ServiceUrl/Bucket (path style).</summary>
        public string PublicBaseUrl { get; set; } = "";
        /// <summary>Empty (bucket default), "private" or "public-read".</summary>
        public string ObjectAcl { get; set; } = "";
        /// <summary>
        /// Optional key pair in clear text. When both are set they are used and SecretFile is ignored;
        /// when both are empty the encrypted SecretFile is read. Never commit a file with these filled in.
        /// </summary>
        public string AccessKey { get; set; } = "";
        public string SecretKey { get; set; } = "";
        public string SecretFile { get; set; } = "s3-secret.dat";

        public bool HasKeysInSettings
        {
            get { return !string.IsNullOrWhiteSpace(AccessKey) && !string.IsNullOrWhiteSpace(SecretKey); }
        }
        public string AuthenticationRegion { get; set; } = "";
        public int TimeoutSeconds { get; set; } = 300;
        public bool VerifyAfterUpload { get; set; } = true;
        public bool VerifyETag { get; set; } = true;

        public string LinkBase()
        {
            if (!string.IsNullOrWhiteSpace(PublicBaseUrl)) return PublicBaseUrl.TrimEnd('/');
            return ServiceUrl.TrimEnd('/') + "/" + Bucket;
        }
    }

    public sealed class DeviceSettings
    {
        /// <summary>Name used in S3 keys and logs, e.g. DWSA1.</summary>
        public string Name { get; set; }
        /// <summary>
        /// Optional: only match WCS rows whose DWS_CODE equals this value. Leave null when
        /// several DWS report the same code (e.g. both DWSA1 and DWSA2 send SND100 to the PLC).
        /// </summary>
        public string TrackDwsCode { get; set; }
    }

    public sealed class ScanSettings
    {
        public int IntervalSeconds { get; set; } = 5;
        public int BackfillScanIntervalSeconds { get; set; } = 30;
        public int MinFileAgeSeconds { get; set; } = 2;
        /// <summary>Files older than this (by LastWriteTime) are treated as backfill.</summary>
        public double RealtimeMaxAgeHours { get; set; } = 6;
        public int DiskStatsIntervalMinutes { get; set; } = 10;
        public List<string> Extensions { get; set; } = new List<string> { ".jpg", ".jpeg", ".png" };
    }

    public sealed class MatchSettings
    {
        public int WindowSeconds { get; set; } = 90;
        /// <summary>Added to the time in the file name before matching (DWS clock correction).</summary>
        public int DwsClockOffsetSeconds { get; set; }
        public int RealtimeTimeoutMinutes { get; set; } = 5;
        public int RetryIntervalSeconds { get; set; } = 20;
    }

    public sealed class UploadSettings
    {
        public int RealtimeWorkers { get; set; } = 2;
        public int BackfillWorkers { get; set; } = 1;
        public double BackfillMaxMBps { get; set; }
        public string BackfillWindow { get; set; } = "";
        public string BackfillFromDate { get; set; }
        public int BackfillMaxPending { get; set; } = 200;
        public int MaxRetries { get; set; } = 30;
    }

    public sealed class CleanupSettings
    {
        public bool DeleteLocalAfterUpload { get; set; } = true;
        public bool DeleteEmptyFolders { get; set; } = true;
    }

    public sealed class WmsSettings
    {
        /// <summary>
        /// "None": uploaded images are closed without calling WSS.
        /// "Measurement": POST each parcel's measurement and S3 links to Url (WSS API-2).
        /// </summary>
        public string Mode { get; set; } = "None";
        /// <summary>WSS API-2, e.g. http://172.17.43.36:9800/wss/api/v1/parcel/measurement</summary>
        public string Url { get; set; } = "";
        public int TimeoutSeconds { get; set; } = 10;
        /// <summary>Extra HTTP headers, e.g. {"Cookie": "SERVERID=A"} as the old WCS sent.</summary>
        public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();
        /// <summary>
        /// measurement_time_in_ms source: "TrackCreateTime" (WCS received the PLC query, WCS clock)
        /// or "ImageCaptureTime" (time in the DWS file name, plus Matching.DwsClockOffsetSeconds).
        /// The other one is the fallback.
        /// </summary>
        public string MeasurementTime { get; set; } = "TrackCreateTime";
        /// <summary>WCS_TRACK.BARCODE values that are not real parcel codes; such parcels are not sent.</summary>
        public List<string> SkipBarcodes { get; set; } = new List<string> { "NOREAD", "NO_READ", "UNKNOWN", "UNREAD", "BARCODE_TOO_LONG" };
        /// <summary>Also send images found by the backfill (old images). Off by default.</summary>
        public bool SendBackfill { get; set; }
        public int MaxRetries { get; set; } = 30;

        [JsonIgnore]
        public bool IsMeasurement
        {
            get { return string.Equals(Mode, "Measurement", StringComparison.OrdinalIgnoreCase); }
        }

        public bool IsSkippedBarcode(string barcode)
        {
            if (string.IsNullOrWhiteSpace(barcode)) return true;
            return (SkipBarcodes ?? new List<string>()).Any(x => string.Equals((x ?? "").Trim(), barcode.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public sealed class MeasurementSettings
    {
        /// <summary>Also append the URL to WCS_MEASUREMENT_UPLOAD.ImageUrlsJson of the matched TrackId.</summary>
        public bool UpdateImageUrlsJson { get; set; }
    }

    /// <summary>
    /// Moving parcels from WCS_TRACK to WCS_TRACK_HIS. The PLC sends no CONFIRM here, so
    /// this service closes the parcel once its image is done (uploaded and sent to WSS).
    /// </summary>
    public sealed class ArchiveSettings
    {
        /// <summary>Move the matched parcel when one of its images becomes Done.</summary>
        public bool MoveTrackOnDone { get; set; } = true;
        /// <summary>Treat the parcel as sorted: ACTUAL_DEST=ALLOC_DEST and SORT_STATE=1 when they are empty.</summary>
        public bool AssumeSorted { get; set; } = true;
        /// <summary>
        /// Fallback: also move parcels older than this that have no image in progress
        /// (no image, NoRead, corrupt, failed). 0 disables the fallback.
        /// </summary>
        public double StaleTrackHours { get; set; } = 24;
        /// <summary>Parcels per fallback transaction.</summary>
        public int BatchSize { get; set; } = 200;
        public int IntervalSeconds { get; set; } = 60;
        /// <summary>A parcel with SEND_STATUS 0 is only moved this long after CREATE_TIME (WCS may still be busy with it).</summary>
        public int UnsentGraceSeconds { get; set; } = 120;

        [JsonIgnore]
        public bool AnyEnabled
        {
            get { return MoveTrackOnDone || StaleTrackHours > 0; }
        }
    }

    public sealed class LogSettings
    {
        /// <summary>Empty = the folder of appsettings.json / the exe.</summary>
        public string Folder { get; set; } = "";
        public int RetentionDays { get; set; } = 30;
        public int SummaryIntervalSeconds { get; set; } = 60;
    }
}
