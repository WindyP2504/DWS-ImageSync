using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace DwsImageSync.Tests
{
    /// <summary>
    /// Full pipeline against a throwaway SQL database (created and dropped by the test) and
    /// an in-memory S3. Needs a SQL Server where the current Windows user may CREATE DATABASE.
    /// Server: env DWS_TEST_SQL (default .\SQLEXPRESS).
    /// </summary>
    internal sealed class EndToEndTests : IDisposable
    {
        private const string Ip = "192.168.100.30";
        private readonly string server = Environment.GetEnvironmentVariable("DWS_TEST_SQL") ?? @".\SQLEXPRESS";
        private readonly string database = "DwsImageSyncTest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        private readonly string root = UnitTests.TempDir();
        private string connectionString;
        private DateTime now;
        private SyncContext ctx;
        private FakeObjectStore store;
        private RecordingWms wms;
        private SyncRepository repo;

        public static bool SqlAvailable(out string reason)
        {
            string server = Environment.GetEnvironmentVariable("DWS_TEST_SQL") ?? @".\SQLEXPRESS";
            try
            {
                using (var conn = new SqlConnection("Data Source=" + server + ";Initial Catalog=master;Integrated Security=True;Connect Timeout=5"))
                {
                    conn.Open();
                }
                reason = null;
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        public void Run()
        {
            CreateDatabase();
            now = DateTime.Now;
            DateTime started = now;

            var settings = AppSettings.Load(Path.Combine(TestPaths.RepoRoot, "config", "appsettings.json"));
            settings.ImageRoot = root;
            settings.ConnectionString = connectionString;
            settings.Scan.MinFileAgeSeconds = 0;
            settings.Upload.MaxRetries = 3;
            settings.Upload.BackfillMaxPending = 100;
            settings.Measurement.UpdateImageUrlsJson = true;
            store = new FakeObjectStore();
            wms = new RecordingWms();
            repo = new SyncRepository(connectionString);
            ctx = new SyncContext(settings, new NullLog(), repo, new SqlTrackLookup(connectionString), store, wms, () => now);
            repo.VerifySchema();

            string today = Path.Combine(root, Ip, now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            string old = Path.Combine(root, Ip, now.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            DateTime t = now.AddSeconds(-40);
            DateTime tOld = now.AddDays(-30).Date.AddHours(9);

            // Parcel stored with the WMS-selected barcode; DWS codes are in WCS_PARCEL_FRAME.
            long frameTrack = InsertTrack("WCS_TRACK", "SELECTED-BY-WMS", t.AddSeconds(23), "00402XG270032|160093715993-7F18");
            Exec("INSERT INTO dbo.WCS_MEASUREMENT_UPLOAD(TrackId,Status) VALUES(" + frameTrack + ",0);");
            long hisTrack = InsertTrack("WCS_TRACK_HIS", "OLDCODE1", tOld.AddSeconds(20), null);
            InsertTrack("WCS_TRACK_HIS", "OLDCODE1", tOld.AddHours(2), null); // same code, other time: must not win
            long failTrack = InsertTrack("WCS_TRACK", "FAILME", t.AddSeconds(10), null);

            string matched = Img(today, "00402XG270032+160093715993-7F18", t);
            string matchedSecond = Img(today, "00402XG270032+160093715993-7F18", t.AddSeconds(1)); // 2nd image, same parcel
            string corrupt = Img(today, "CUT123", t, truncated: true);
            string noRead = Img(today, "NOREAD", t);
            string waiting = Img(today, "LATECODE", t);
            string failing = Img(today, "FAILME", t);
            string oldMatched = Img(old, "OLDCODE1", tOld);
            string oldUnmatched = Img(old, "NOTINWCS", tOld);
            File.WriteAllText(Path.Combine(today, "abc.uploading"), "partial");
            Directory.CreateDirectory(Path.Combine(root, Ip, "not-a-date"));
            store.FailPut = k => k.Contains("FAILME");

            var scanner = new Scanner(ctx);
            Assert.Equal(6, scanner.ScanRecent(), "recent files registered (.uploading ignored)");
            Assert.Equal(0, scanner.ScanRecent(), "second scan registers nothing new");
            Assert.Equal(2, scanner.ScanBackfill(), "old files registered by backfill scan");
            Assert.True(Row(oldMatched).IsBackfill && !Row(matched).IsBackfill, "lanes assigned by age");

            new Matcher(ctx).RunOnce();
            Assert.Equal(MatchKind.Matched, Row(matched).MatchKind, "matched through RequestParcelCode");
            Assert.Equal(frameTrack, Row(matched).TrackId.Value, "matched TrackId");
            Assert.Equal(MatchKind.Corrupt, Row(corrupt).MatchKind, "truncated jpeg");
            Assert.Equal(MatchKind.Unmatched, Row(noRead).MatchKind, "NOREAD");
            Assert.Equal(MatchKind.Pending, Row(waiting).MatchKind, "realtime image waits for its parcel");
            Assert.Equal(hisTrack, Row(oldMatched).TrackId.Value, "backfill matched in WCS_TRACK_HIS, closest time");
            Assert.Equal(MatchKind.Unmatched, Row(oldUnmatched).MatchKind, "backfill does not wait");

            // The parcel arrives late in WCS: matched on the retry.
            long lateTrack = InsertTrack("WCS_TRACK", "LATECODE", t.AddSeconds(5), null);
            // Same code already on S3 that day from another scan: must not be overwritten.
            string dayFolder = "DWSA1/" + t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "/";
            store.Objects[dayFolder + "LATECODE.jpg"] = new byte[] { 1, 2, 3 };
            now = now.AddSeconds(30);
            new Matcher(ctx).RunOnce();
            Assert.Equal(lateTrack, Row(waiting).TrackId.Value, "late parcel matched on retry");

            DrainUploads();
            Assert.Equal(SyncStatus.Uploaded, Row(matched).Status, "uploaded");
            string key = Row(matched).ObjectKey;
            Assert.Equal(dayFolder + "SELECTED-BY-WMS.jpg", key, "matched image named after WCS_TRACK.BARCODE (code chosen by WSS)");
            Assert.Equal(dayFolder + "SELECTED-BY-WMS_2.jpg", Row(matchedSecond).ObjectKey, "second image of the parcel numbered");
            Assert.Equal(dayFolder + "LATECODE_2.jpg", Row(waiting).ObjectKey, "existing object with that name kept, next number used");
            Assert.True(store.Objects[dayFolder + "LATECODE.jpg"].Length == 3, "earlier object not overwritten");
            Assert.True(store.Objects.ContainsKey(key), "object stored");
            Assert.True(Row(matched).S3Url.StartsWith("https://s3-north1.viettelidc.com.vn/kv2-images-test/DWSA1/"), "url saved");
            Assert.True(Row(corrupt).ObjectKey.StartsWith("corrupt/DWSA1/"), "corrupt prefix");
            Assert.True(Row(noRead).ObjectKey.StartsWith("unmatched/DWSA1/"), "unmatched prefix");
            Assert.True(Row(oldMatched).ObjectKey.StartsWith("DWSA1/" + tOld.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), "old image keyed by its own day");
            string json = Scalar("SELECT ImageUrlsJson FROM dbo.WCS_MEASUREMENT_UPLOAD WHERE TrackId=" + frameTrack) as string;
            Assert.True(json != null && json.Contains(Row(matched).S3Url), "ImageUrlsJson updated");

            // FAILME: retried with backoff, then Failed and kept on disk.
            Assert.Equal(1, Row(failing).RetryCount, "first failure scheduled for retry");
            for (int i = 0; i < 3; i++)
            {
                now = now.AddHours(1);
                DrainUploads();
            }
            Assert.Equal(SyncStatus.Failed, Row(failing).Status, "gave up after MaxRetries");

            // A file that changes after upload is uploaded again instead of being deleted.
            File.AppendAllText(matched, "changed");
            File.SetLastWriteTime(matched, now.AddSeconds(-5));

            Assert.True(new WmsSender(ctx).RunOnce() > 0, "WMS step ran");
            Assert.Equal(3, wms.Sent.Count, "only realtime matched images go to WMS (backfill not sent)");
            Assert.True(wms.Sent.Any(p => p.TrackId == frameTrack && p.Barcode == "SELECTED-BY-WMS" && p.Weight == 9060), "payload has WCS data");
            ParcelImagePayload sent = wms.Sent.First(p => p.TrackId == frameTrack);
            ParcelImagePayload sentLast = wms.Sent.Last(p => p.TrackId == frameTrack);
            Assert.True(sentLast.Urls != null && sentLast.Urls.Count == 2 && sentLast.Urls.Contains(Row(matched).S3Url) &&
                        sentLast.Urls.Contains(Row(matchedSecond).S3Url), "payload lists both S3 links of the parcel");
            Assert.True(Math.Abs((sent.MeasurementTime.Value - t.AddSeconds(23)).TotalMilliseconds) < 10,
                "measurement time = WCS_TRACK.CREATE_TIME (DATETIME rounds to ~3 ms)");
            Assert.Equal(3, Convert.ToInt32(Scalar("SELECT COUNT(*) FROM dbo.DWS_IMAGE_SYNC WHERE Status=3 AND WmsSentAt IS NOT NULL")), "sent rows Done with WmsSentAt");

            // No PLC CONFIRM: the parcel moves to WCS_TRACK_HIS once its image is done.
            Assert.Equal(0, Count("WCS_TRACK", frameTrack), "sent parcel left WCS_TRACK");
            Assert.Equal(1, Count("WCS_TRACK_HIS", frameTrack), "sent parcel is in WCS_TRACK_HIS with the same Id");
            Assert.Equal("2|7|1|SND100|SELECTED-BY-WMS|{\"flag\":\"1\"}", Convert.ToString(Scalar(
                "SELECT CONCAT(SEND_STATUS,'|',ACTUAL_DEST,'|',SORT_STATE,'|',DWS_CODE,'|',BARCODE,'|',SHOW_MSG) FROM dbo.WCS_TRACK_HIS WHERE Id=" + frameTrack)),
                "SEND_STATUS=2, assumed sorted to ALLOC_DEST, other columns kept");
            Assert.Equal(1, Count("WCS_TRACK_HIS", lateTrack), "late parcel moved too");
            Assert.Equal(1, Count("WCS_TRACK", failTrack), "parcel whose upload failed stays in WCS_TRACK");

            new Cleanup(ctx).RunOnce();
            Assert.True(File.Exists(matched), "changed file kept");
            Assert.Equal(SyncStatus.ReadyToUpload, Row(matched).Status, "changed file queued again");
            foreach (string f in new[] { matchedSecond, corrupt, noRead, waiting, oldMatched, oldUnmatched })
            {
                Assert.True(!File.Exists(f), "deleted after verified upload: " + Path.GetFileName(f));
                Assert.True(Row(f, true).DeletedAt.HasValue, "DeletedAt set: " + Path.GetFileName(f));
            }
            Assert.True(File.Exists(failing), "failed upload is never deleted");
            Assert.True(!Directory.Exists(old), "empty old day folder removed");
            Assert.True(Directory.Exists(today), "today's folder kept");

            DrainUploads();
            new WmsSender(ctx).RunOnce();
            new Cleanup(ctx).RunOnce();
            Assert.True(!File.Exists(matched), "changed file deleted after second upload");
            Assert.True(store.Objects[key].Length == 4096 + "changed".Length, "S3 has the changed content");

            // ETag mismatch: never marked uploaded, never deleted.
            string bad = Img(today, "BADETAG", now.AddSeconds(-60));
            store.WrongETag = k => k.Contains("BADETAG");
            scanner.ScanRecent();
            now = now.AddMinutes(10);
            new Matcher(ctx).RunOnce();
            DrainUploads();
            new Cleanup(ctx).RunOnce();
            Assert.Equal(SyncStatus.ReadyToUpload, Row(bad).Status, "ETag mismatch is retried");
            Assert.True(File.Exists(bad), "ETag mismatch keeps the file");

            // A deleted path can arrive again (same name) and is registered as a new row.
            string again = Img(old, "OLDCODE1", tOld);
            Assert.Equal(oldMatched, again, "same path reused");
            Assert.Equal(1, new Scanner(ctx).ScanBackfill(), "re-arrived file registered again");

            // Fallback: parcels that never get a finished image move after Archive.StaleTrackHours.
            long stale = InsertTrack("WCS_TRACK", "STALE-NO-IMAGE", now.AddHours(-30), null);
            long staleUnsent = InsertTrack("WCS_TRACK", "STALE-UNSENT", now.AddHours(-30), null, sendStatus: 0);
            long staleBusy = InsertTrack("WCS_TRACK", "STALE-BUSY", now.AddHours(-30), null);
            long recent = InsertTrack("WCS_TRACK", "RECENT", now.AddHours(-1), null);
            Exec("UPDATE dbo.DWS_IMAGE_SYNC SET TrackId=" + staleBusy + " WHERE Id=" + Row(bad).Id + ";"); // image still uploading
            Assert.Equal(2, ctx.Archiver.ArchiveStale(now), "stale parcels moved");
            Assert.Equal(1, Count("WCS_TRACK_HIS", stale), "stale parcel without image moved");
            Assert.Equal(1, Count("WCS_TRACK_HIS", staleUnsent), "stale parcel with SEND_STATUS 0 moved");
            Assert.Equal(1, Count("WCS_TRACK", staleBusy), "parcel with an image in progress waits");
            Assert.Equal(1, Count("WCS_TRACK", recent), "recent parcel waits");
            Assert.Equal(1, Count("WCS_TRACK", failTrack), "failed-upload parcel is recent, waits");
            Assert.Equal(0, ctx.Archiver.ArchiveStale(now), "nothing left to move");
            ctx.Settings.Archive.BatchSize = 1;
            Exec("UPDATE dbo.DWS_IMAGE_SYNC SET TrackId=NULL WHERE Id=" + Row(bad).Id + ";");
            Exec("UPDATE dbo.WCS_TRACK SET CREATE_TIME=DATEADD(HOUR,-30,CREATE_TIME);");
            Assert.Equal(1, ctx.Archiver.ArchiveStale(now), "batch size respected");
            ctx.Settings.Archive.BatchSize = 200;

            // Count from the test start: the fake clock moves ~3 h ahead and may pass midnight.
            SyncSummary summary = repo.GetSummary(now, started.AddMinutes(-1));
            Assert.True(summary.Failed >= 1 && summary.UploadedLastInterval >= 6, "summary counts");

            // Monitor window queries (read-only).
            var monitor = new MonitorQueries(connectionString);
            MonitorSummary ms = monitor.Summary(started);
            Assert.True(ms.FailedOnDisk >= 1 && ms.UploadedToday >= 6 && ms.MatchedToday >= 4 && ms.SentToWssToday >= 3 && ms.LastUploadAt.HasValue,
                "monitor summary counts");
            List<MonitorImageRow> latest = monitor.RecentImages(50, null);
            Assert.True(latest.Count >= 8 && latest[0].Id > latest[latest.Count - 1].Id, "monitor lists newest images first");
            List<MonitorImageRow> found = monitor.RecentImages(50, "FAILME");
            Assert.True(found.Count == 1 && found[0].Status == SyncStatus.Failed, "monitor search by barcode");
            Assert.Equal(0, monitor.RecentImages(50, "NO_SUCH_%CODE").Count, "search text is not a LIKE pattern");
            Assert.True(monitor.Problems(50).Exists(r => r.Id == found[0].Id), "failed image listed under problems");
        }

        private void DrainUploads()
        {
            var rt = new Uploader(ctx, WorkLane.Realtime, new ByteRateLimiter(0));
            var bf = new Uploader(ctx, WorkLane.Backfill, new ByteRateLimiter(0));
            for (int i = 0; i < 100 && (rt.RunOnce(CancellationToken.None) | bf.RunOnce(CancellationToken.None)); i++)
            {
            }
        }

        private string Img(string folder, string codes, DateTime time, bool truncated = false)
        {
            string path = Path.Combine(folder, codes + "_" + time.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".jpg");
            Images.WriteJpeg(path, 4096, truncated);
            File.SetLastWriteTime(path, time.AddSeconds(23));
            return path;
        }

        private ImageRecord Row(string path, bool includeDeleted = false)
        {
            using (var conn = new SqlConnection(connectionString))
            using (var cmd = new SqlCommand("SELECT TOP 1 Id,MatchKind,TrackId,Status,RetryCount,ObjectKey,S3Url,IsBackfill,DeletedAt FROM dbo.DWS_IMAGE_SYNC WHERE FilePath=@p " +
                                            (includeDeleted ? "" : "AND DeletedAt IS NULL ") + "ORDER BY Id DESC", conn))
            {
                cmd.Parameters.AddWithValue("@p", path);
                conn.Open();
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    if (!r.Read()) throw new Exception("No row for " + path);
                    return new ImageRecord
                    {
                        Id = r.GetInt64(0),
                        MatchKind = (MatchKind)r.GetByte(1),
                        TrackId = r.IsDBNull(2) ? (long?)null : r.GetInt64(2),
                        Status = (SyncStatus)r.GetByte(3),
                        RetryCount = r.GetInt32(4),
                        ObjectKey = r.IsDBNull(5) ? null : r.GetString(5),
                        S3Url = r.IsDBNull(6) ? null : r.GetString(6),
                        IsBackfill = r.GetBoolean(7),
                        DeletedAt = r.IsDBNull(8) ? (DateTime?)null : r.GetDateTime(8)
                    };
                }
            }
        }

        private int Count(string table, long id)
        {
            return Convert.ToInt32(Scalar("SELECT COUNT(*) FROM dbo." + table + " WHERE Id=" + id));
        }

        private long InsertTrack(string table, string barcode, DateTime created, string frameCodes, int sendStatus = 1)
        {
            object id = Scalar(
                (table == "WCS_TRACK_HIS" ? "DECLARE @id BIGINT = (SELECT ISNULL(MAX(Id),0)+1000 FROM dbo.WCS_TRACK_HIS); SET IDENTITY_INSERT dbo.WCS_TRACK_HIS ON;" +
                                            "INSERT INTO dbo.WCS_TRACK_HIS(Id,BARCODE,WEIGHT,VOLUME,HEIGHT,LENGTH,WIDTH,DWS_CODE,ALLOC_DEST,SEND_STATUS,SHOW_MSG,CREATE_TIME) VALUES(@id,@b,9060,35990,263,482,281,'SND100',7,2,N'old',@t);" +
                                            "SET IDENTITY_INSERT dbo.WCS_TRACK_HIS OFF; SELECT @id;"
                                          : "INSERT INTO dbo.WCS_TRACK(BARCODE,WEIGHT,VOLUME,HEIGHT,LENGTH,WIDTH,DWS_CODE,ALLOC_DEST,SEND_STATUS,SHOW_MSG,CREATE_TIME) VALUES(@b,9060,35990,263,482,281,'SND100',7,@s,N'{\"flag\":\"1\"}',@t); SELECT CAST(SCOPE_IDENTITY() AS BIGINT);"),
                new SqlParameter("@b", barcode), new SqlParameter("@t", System.Data.SqlDbType.DateTime2) { Value = created },
                new SqlParameter("@s", (byte)sendStatus));
            long trackId = Convert.ToInt64(id);
            if (frameCodes != null)
                Scalar("INSERT INTO dbo.WCS_PARCEL_FRAME(TrackId,RequestParcelCode) VALUES(@id,@c);",
                    new SqlParameter("@id", trackId), new SqlParameter("@c", frameCodes));
            return trackId;
        }

        private void CreateDatabase()
        {
            using (var conn = new SqlConnection("Data Source=" + server + ";Initial Catalog=master;Integrated Security=True"))
            {
                conn.Open();
                new SqlCommand("CREATE DATABASE [" + database + "];", conn).ExecuteNonQuery();
            }
            connectionString = "Data Source=" + server + ";Initial Catalog=" + database + ";Integrated Security=True;Connect Timeout=10";
            // Minimal copies of the WCS tables the service reads.
            Exec(@"
CREATE TABLE dbo.WCS_TRACK (Id BIGINT IDENTITY(1,1) PRIMARY KEY, BARCODE VARCHAR(100) NOT NULL, WEIGHT INT, VOLUME INT, HEIGHT INT, LENGTH INT, WIDTH INT,
    SEQ INT, PLAN_CODE VARCHAR(30), DWS_ID INT, DEVICE_CODE NCHAR(10), DEVICE_TYPE NCHAR(10), TO_DEST INT, ALLOC_DEST INT, ACTUAL_DEST INT,
    SEND_STATUS TINYINT, SORT_STATE TINYINT, CREATE_TIME DATETIME2 NOT NULL DEFAULT SYSDATETIME(), SEND_TIME DATETIME2, SHOW_MSG NVARCHAR(300), DWS_CODE VARCHAR(20));
CREATE TABLE dbo.WCS_TRACK_HIS (Id BIGINT IDENTITY(1,1) PRIMARY KEY, BARCODE VARCHAR(100) NOT NULL, WEIGHT INT, VOLUME INT, HEIGHT INT, LENGTH INT, WIDTH INT,
    SEQ INT, PLAN_CODE VARCHAR(30), DWS_ID INT, DEVICE_CODE NCHAR(10), DEVICE_TYPE NCHAR(10), TO_DEST INT, ALLOC_DEST INT, ACTUAL_DEST INT,
    SEND_STATUS TINYINT, SORT_STATE TINYINT, CREATE_TIME DATETIME2 NOT NULL DEFAULT SYSDATETIME(), SEND_TIME DATETIME2, SHOW_MSG NVARCHAR(300), DWS_CODE VARCHAR(20));
CREATE TABLE dbo.WCS_PARCEL_FRAME (TrackId BIGINT PRIMARY KEY, RequestParcelCode VARCHAR(155));
CREATE TABLE dbo.WCS_MEASUREMENT_UPLOAD (TrackId BIGINT PRIMARY KEY, Status TINYINT NOT NULL DEFAULT 0, ClaimToken UNIQUEIDENTIFIER NULL, ImageUrlsJson NVARCHAR(MAX) NULL);");
            string script = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "sql", "01_DWS_IMAGE_SYNC.sql"));
            for (int run = 0; run < 2; run++) // running the script twice must be harmless
                foreach (string batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    if (batch.Trim().Length > 0) Exec(batch);
        }

        private void Exec(string sql)
        {
            Scalar(sql);
        }

        private object Scalar(string sql, params SqlParameter[] parameters)
        {
            using (var conn = new SqlConnection(connectionString))
            using (var cmd = new SqlCommand(sql, conn))
            {
                cmd.Parameters.AddRange(parameters);
                conn.Open();
                return cmd.ExecuteScalar();
            }
        }

        public void Dispose()
        {
            SqlConnection.ClearAllPools();
            try
            {
                using (var conn = new SqlConnection("Data Source=" + server + ";Initial Catalog=master;Integrated Security=True"))
                {
                    conn.Open();
                    new SqlCommand("IF DB_ID(N'" + database + "') IS NOT NULL BEGIN ALTER DATABASE [" + database +
                                   "] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [" + database + "]; END", conn).ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("        warning: could not drop test database " + database + ": " + ex.Message);
            }
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
