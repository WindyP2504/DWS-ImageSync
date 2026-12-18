using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace DwsImageSync.WssSimulator
{
    /// <summary>Creates a throw-away WCS database with the real WCS_TRACK / WCS_TRACK_HIS / WCS_PARCEL_FRAME layout.</summary>
    internal static class TestDatabase
    {
        private const string WcsTables = @"
IF OBJECT_ID(N'dbo.WCS_TRACK', N'U') IS NULL
CREATE TABLE dbo.WCS_TRACK (
    Id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY, BARCODE VARCHAR(100) NOT NULL,
    WEIGHT INT NULL, VOLUME INT NULL, HEIGHT INT NULL, LENGTH INT NULL, WIDTH INT NULL, SEQ INT NULL,
    PLAN_CODE VARCHAR(30) NULL, DWS_ID INT NULL, DEVICE_CODE NCHAR(10) NULL, DEVICE_TYPE NCHAR(10) NULL,
    TO_DEST INT NULL, ALLOC_DEST INT NULL, ACTUAL_DEST INT NULL, SEND_STATUS TINYINT NULL, SORT_STATE TINYINT NULL,
    CREATE_TIME DATETIME2 NOT NULL DEFAULT SYSDATETIME(), SEND_TIME DATETIME2 NULL, SHOW_MSG NVARCHAR(300) NULL,
    DWS_CODE VARCHAR(20) NULL);
IF OBJECT_ID(N'dbo.WCS_TRACK_HIS', N'U') IS NULL
CREATE TABLE dbo.WCS_TRACK_HIS (
    Id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY, BARCODE VARCHAR(100) NOT NULL,
    WEIGHT INT NULL, VOLUME INT NULL, HEIGHT INT NULL, LENGTH INT NULL, WIDTH INT NULL, SEQ INT NULL,
    PLAN_CODE VARCHAR(30) NULL, DWS_ID INT NULL, DEVICE_CODE NCHAR(10) NULL, DEVICE_TYPE NCHAR(10) NULL,
    TO_DEST INT NULL, ALLOC_DEST INT NULL, ACTUAL_DEST INT NULL, SEND_STATUS TINYINT NULL, SORT_STATE TINYINT NULL,
    CREATE_TIME DATETIME2 NOT NULL DEFAULT SYSDATETIME(), SEND_TIME DATETIME2 NULL, SHOW_MSG NVARCHAR(300) NULL,
    DWS_CODE VARCHAR(20) NULL);
IF OBJECT_ID(N'dbo.WCS_PARCEL_FRAME', N'U') IS NULL
CREATE TABLE dbo.WCS_PARCEL_FRAME (
    TrackId BIGINT NOT NULL PRIMARY KEY, DeviceCode NCHAR(10) NOT NULL, Seq INT NOT NULL,
    BarcodeHash CHAR(64) NOT NULL, RequestParcelCode VARCHAR(155) NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME());
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_WCS_PARCEL_FRAME_MATCH' AND object_id=OBJECT_ID(N'dbo.WCS_PARCEL_FRAME'))
    CREATE INDEX IX_WCS_PARCEL_FRAME_MATCH ON dbo.WCS_PARCEL_FRAME(DeviceCode, Seq, BarcodeHash);";

        public static void Setup(string connectionString, bool recreate, string syncSqlFile)
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            string database = builder.InitialCatalog;
            if (string.IsNullOrWhiteSpace(database)) throw new ArgumentException("The connection string needs an Initial Catalog.");
            // Safety: this tool creates and drops databases. Never touch a production WCS database.
            if (database.IndexOf("SIM", StringComparison.OrdinalIgnoreCase) < 0 && database.IndexOf("TEST", StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidOperationException("Refusing to use database '" + database + "': its name must contain SIM or TEST.");

            builder.InitialCatalog = "master";
            using (var conn = new SqlConnection(builder.ConnectionString))
            {
                conn.Open();
                string name = database.Replace("]", "]]");
                if (recreate)
                    Exec(conn, "IF DB_ID(@Db) IS NOT NULL BEGIN ALTER DATABASE [" + name + "] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [" + name + "]; END", database);
                Exec(conn, "IF DB_ID(@Db) IS NULL CREATE DATABASE [" + name + "];", database);
            }

            using (var conn = new SqlConnection(connectionString))
            {
                conn.Open();
                Exec(conn, WcsTables, null);
                if (!string.IsNullOrEmpty(syncSqlFile))
                {
                    foreach (string batch in Regex.Split(File.ReadAllText(syncSqlFile), @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                        if (batch.Trim().Length > 0) Exec(conn, batch, null);
                }
            }
            Console.WriteLine("Database " + database + " ready" + (recreate ? " (recreated)" : "") +
                              (string.IsNullOrEmpty(syncSqlFile) ? "" : ", " + Path.GetFileName(syncSqlFile) + " applied"));
        }

        private static void Exec(SqlConnection conn, string sql, string database)
        {
            using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 })
            {
                if (database != null) cmd.Parameters.Add("@Db", SqlDbType.NVarChar, 128).Value = database;
                cmd.ExecuteNonQuery();
            }
        }
    }

    /// <summary>
    /// Plays WCS for every image in the DWS folder: asks WSS API-1 with all codes joined by '|',
    /// then writes WCS_TRACK + WCS_PARCEL_FRAME exactly as WCS ParcelProcessor does
    /// (WCS_TRACK.BARCODE = the code WSS returned with a usable chute, otherwise the first scanned code).
    /// Weight and size are made-up but stable per image (the real ones are only printed on the image).
    /// </summary>
    internal sealed class WcsSeeder
    {
        private readonly SimConfig config;
        private readonly string connectionString;
        private readonly string wssUrl;
        private readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        private int seq;

        public WcsSeeder(SimConfig config, string connectionString, string wssBaseUrl)
        {
            this.config = config;
            this.connectionString = connectionString;
            wssUrl = wssBaseUrl.TrimEnd('/') + WssService.DestinationPath;
        }

        public int Run(string imageRoot)
        {
            var extensions = new[] { ".jpg", ".jpeg", ".png" };
            int created = 0, skipped = 0;
            using (var conn = new SqlConnection(connectionString))
            {
                conn.Open();
                seq = Convert.ToInt32(Scalar(conn, "SELECT ISNULL(MAX(SEQ),0) FROM (SELECT SEQ FROM dbo.WCS_TRACK UNION ALL SELECT SEQ FROM dbo.WCS_TRACK_HIS) s;"));
                Console.WriteLine(string.Format("{0,-58} {1,-20} {2,-20} {3,5} {4}", "IMAGE", "WSS KEPT", "WCS_TRACK.BARCODE", "POS", "NOTE"));
                foreach (DayFolder folder in ImageFolder.ListDayFolders(imageRoot))
                {
                    SeedDevice device;
                    if (!config.Seed.Devices.TryGetValue(folder.DwsIp, out device)) device = new SeedDevice();
                    foreach (FileInfo file in ImageFolder.ImageFiles(folder, extensions).OrderBy(f => f.Name))
                    {
                        ParsedImageName name = ImageFileName.Parse(file.Name);
                        if (!name.IsValid || !name.CaptureTime.HasValue)
                        {
                            Console.WriteLine(string.Format("{0,-58} skipped: name is not <codes>_<yyyyMMddHHmmss>", Short(file.Name)));
                            skipped++;
                            continue;
                        }
                        if (SeedOne(conn, file.Name, name, device)) created++;
                        else skipped++;
                    }
                }
            }
            Console.WriteLine(created + " parcel(s) created, " + skipped + " skipped.");
            return created;
        }

        private bool SeedOne(SqlConnection conn, string fileName, ParsedImageName name, SeedDevice device)
        {
            List<string> candidates = name.Barcodes.Where(c => !IsNoRead(c)).ToList();
            string request = string.Join("|", candidates);
            DateTime createTime = name.CaptureTime.Value.AddSeconds(config.Seed.QueryDelaySeconds);

            if (Convert.ToInt32(Scalar(conn, @"
SELECT COUNT(*) FROM dbo.WCS_PARCEL_FRAME f
WHERE ISNULL(f.RequestParcelCode,'')=@Req AND f.DeviceCode=@Dev
  AND EXISTS (SELECT 1 FROM dbo.WCS_TRACK t WHERE t.Id=f.TrackId AND t.CREATE_TIME=@T
              UNION ALL SELECT 1 FROM dbo.WCS_TRACK_HIS h WHERE h.Id=f.TrackId AND h.CREATE_TIME=@T);",
                    P("@Req", request), P("@Dev", device.DeviceCode), P("@T", createTime))) > 0)
            {
                Console.WriteLine(string.Format("{0,-58} already in the database", Short(fileName)));
                return false;
            }

            // ---- WCS ParcelProcessor: ask WSS, keep a usable route ----
            string barcode = candidates.FirstOrDefault() ?? "NO_READ";
            string wssKept = "-", note = "", raw = null;
            int? way = null;
            int allocDest = 99;
            bool transportFailed = false, flagFailed = false, routed = false;
            if (candidates.Count > 0)
            {
                string url = wssUrl + "?parcel_code=" + Uri.EscapeDataString(request) + "&scanner_type=" + config.Seed.ScannerType +
                             "&device_type=" + config.Seed.ApiDeviceType + "&device_id=" + device.WssDeviceId;
                try
                {
                    raw = http.GetStringAsync(url).GetAwaiter().GetResult();
                    JObject json = JObject.Parse(raw);
                    if ((string)json["flag"] != "1")
                    {
                        flagFailed = true;
                        note = "WSS flag " + json["flag"];
                    }
                    else
                    {
                        var positions = new List<Tuple<string, int, int>>();
                        foreach (JObject dest in (JArray)json["dest"])
                        {
                            string code = ((string)dest["parcel_code"] ?? "").Trim();
                            if (code.Length == 0 && candidates.Count == 1) code = candidates[0];
                            if (!candidates.Contains(code)) throw new InvalidDataException("dest parcel_code not in query: " + code);
                            wssKept = code;
                            int w;
                            int pos;
                            if (int.TryParse((string)dest["way"], out w) && w != -1 &&
                                config.Seed.WayToPosition.TryGetValue(w.ToString(), out pos) && pos != 99)
                                positions.Add(Tuple.Create(code, w, pos));
                        }
                        if (positions.Select(p => p.Item3).Distinct().Count() == 1)
                        {
                            barcode = positions[0].Item1;
                            way = positions[0].Item2;
                            allocDest = positions[0].Item3;
                            routed = true;
                        }
                        else note = positions.Count > 1 ? "conflicting chutes" : "no chute (NO_MAPPED_BARCODE)";
                    }
                }
                catch (Exception ex)
                {
                    transportFailed = true;
                    allocDest = 0;
                    note = "WSS lookup failed: " + ex.GetBaseException().Message;
                }
            }
            else note = "NoRead, WSS not asked";

            string showMsg = routed ? raw : transportFailed ? "WMS_ERROR: barcode lookup failed" : flagFailed ? "WSS_FLAG_NOT_1" : "NO_MAPPED_BARCODE";
            if (!routed && wssKept != "-" && wssKept != barcode)
                note += "; WSS kept " + wssKept + " but WCS stores " + barcode;

            // ---- WCS GetOrCreateReceivedTrack + UpdateTrackRouting/Failure + UpdateSendStatus(1) ----
            seq = seq % 255 + 1;
            int[] size = FakeMeasurement(fileName);
            long trackId = Convert.ToInt64(Scalar(conn, @"
SET XACT_ABORT ON;
BEGIN TRAN;
INSERT INTO dbo.WCS_TRACK
    (BARCODE,WEIGHT,VOLUME,HEIGHT,LENGTH,WIDTH,SEQ,PLAN_CODE,DWS_ID,DWS_CODE,DEVICE_CODE,DEVICE_TYPE,
     TO_DEST,ALLOC_DEST,ACTUAL_DEST,SEND_STATUS,SORT_STATE,CREATE_TIME,SEND_TIME,SHOW_MSG)
VALUES
    (@Barcode,@Weight,@Volume,@Height,@Length,@Width,@Seq,@Plan,NULL,@DwsCode,@Dev,@DevType,
     @ToDest,@Alloc,NULL,1,NULL,@T,DATEADD(MILLISECOND,150,@T),@Msg);
DECLARE @Id BIGINT = CAST(SCOPE_IDENTITY() AS BIGINT);
INSERT INTO dbo.WCS_PARCEL_FRAME(TrackId,DeviceCode,Seq,BarcodeHash,RequestParcelCode) VALUES(@Id,@Dev,@Seq,@Hash,@Req);
COMMIT;
SELECT @Id;",
                P("@Barcode", barcode), P("@Weight", size[0]), P("@Volume", size[1] * size[2] * size[3] / 1000), P("@Height", size[3]),
                P("@Length", size[1]), P("@Width", size[2]), P("@Seq", seq), P("@Plan", config.Seed.PlanCode),
                P("@DwsCode", config.Seed.DwsCode), P("@Dev", device.DeviceCode), P("@DevType", config.Seed.DbDeviceType),
                P("@ToDest", (object)way ?? DBNull.Value), P("@Alloc", allocDest), P("@T", createTime),
                P("@Msg", showMsg == null ? (object)DBNull.Value : (showMsg.Length > 300 ? showMsg.Substring(0, 300) : showMsg)),
                P("@Hash", Sha256(request)), P("@Req", request.Length > 0 ? (object)request : DBNull.Value)));

            Console.ForegroundColor = routed ? ConsoleColor.Green : ConsoleColor.Yellow;
            Console.WriteLine(string.Format("{0,-58} {1,-20} {2,-20} {3,5} TrackId {4}{5}", Short(fileName), wssKept, barcode, allocDest, trackId,
                note.Length > 0 ? " | " + note.TrimStart(';', ' ') : ""));
            Console.ResetColor();
            return true;
        }

        private bool IsNoRead(string code)
        {
            return string.IsNullOrWhiteSpace(code) || config.Seed.NoReadCodes.Any(c => string.Equals(c, code.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Weight (g), length, width, height (mm): stable per file name.</summary>
        private static int[] FakeMeasurement(string fileName)
        {
            byte[] h;
            using (var sha = SHA256.Create()) h = sha.ComputeHash(Encoding.UTF8.GetBytes(fileName));
            return new[] { 300 + (h[0] << 8 | h[1]) % 14700, 150 + h[2] % 450, 100 + h[3] % 300, 50 + h[4] % 250 };
        }

        private static string Sha256(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes(text ?? ""))).Replace("-", "");
        }

        private static string Short(string name)
        {
            return name.Length <= 58 ? name : name.Substring(0, 55) + "...";
        }

        private static SqlParameter P(string name, object value)
        {
            var p = new SqlParameter(name, value ?? DBNull.Value);
            if (value is DateTime) p.SqlDbType = SqlDbType.DateTime2;
            return p;
        }

        private static object Scalar(SqlConnection conn, string sql, params SqlParameter[] parameters)
        {
            using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 })
            {
                cmd.Parameters.AddRange(parameters);
                return cmd.ExecuteScalar();
            }
        }
    }
}
