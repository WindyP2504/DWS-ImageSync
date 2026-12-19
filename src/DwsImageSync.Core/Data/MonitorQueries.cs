using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;

namespace DwsImageSync
{
    public sealed class MonitorSummary
    {
        public long RealtimeWaiting;
        public long BackfillWaiting;
        public long BackfillWaitingBytes;
        public long UploadedNotDeleted;
        public long FailedOnDisk;
        public long WaitingForWss;
        public long UploadedToday;
        public long UploadedTodayBytes;
        public long MatchedToday;
        public long UnmatchedToday;
        public long CorruptToday;
        public long SentToWssToday;
        public long FailedToday;
        public DateTime? LastUploadAt;
    }

    public sealed class MonitorImageRow
    {
        public long Id;
        public string DeviceName;
        public string FileName;
        public DateTime? CaptureTime;
        public MatchKind MatchKind;
        public long? TrackId;
        public SyncStatus Status;
        public int RetryCount;
        public DateTime? UploadedAt;
        public DateTime? WmsSentAt;
        public DateTime? DeletedAt;
        public string S3Url;
        public string LastError;
        public DateTime UpdatedAt;
    }

    /// <summary>
    /// Read-only queries for the monitor window. Nothing here writes to the database, so the
    /// monitor can be opened and closed at any time while the service works.
    /// </summary>
    public sealed class MonitorQueries
    {
        private const int CommandTimeoutSeconds = 15;
        private readonly string connectionString;

        public MonitorQueries(string connectionString)
        {
            this.connectionString = connectionString;
        }

        public MonitorSummary Summary(DateTime now)
        {
            // Each part uses one of the filtered indexes of dbo.DWS_IMAGE_SYNC (no full scan).
            const string sql = @"
SELECT
    ISNULL(SUM(CASE WHEN Status IN (0,1) AND IsBackfill=0 THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status IN (0,1) AND IsBackfill=1 THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status IN (0,1) AND IsBackfill=1 THEN FileSize ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status IN (2,3) THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status=9 THEN 1 ELSE 0 END),0)
FROM dbo.DWS_IMAGE_SYNC WHERE DeletedAt IS NULL;

SELECT COUNT_BIG(*) FROM dbo.DWS_IMAGE_SYNC WHERE Status = 2;

SELECT
    COUNT_BIG(*),
    ISNULL(SUM(FileSize),0),
    ISNULL(SUM(CASE WHEN MatchKind=1 THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN MatchKind=2 THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN MatchKind=3 THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN WmsSentAt IS NOT NULL THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status=9 THEN 1 ELSE 0 END),0)
FROM dbo.DWS_IMAGE_SYNC WHERE UploadedAt >= @Today;

SELECT TOP (1) UploadedAt FROM dbo.DWS_IMAGE_SYNC WHERE UploadedAt IS NOT NULL ORDER BY UploadedAt DESC;";
            var s = new MonitorSummary();
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            {
                cmd.Parameters.Add("@Today", SqlDbType.DateTime2).Value = now.Date;
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    r.Read();
                    s.RealtimeWaiting = Convert.ToInt64(r[0]);
                    s.BackfillWaiting = Convert.ToInt64(r[1]);
                    s.BackfillWaitingBytes = Convert.ToInt64(r[2]);
                    s.UploadedNotDeleted = Convert.ToInt64(r[3]);
                    s.FailedOnDisk = Convert.ToInt64(r[4]);
                    r.NextResult();
                    r.Read();
                    s.WaitingForWss = Convert.ToInt64(r[0]);
                    r.NextResult();
                    r.Read();
                    s.UploadedToday = Convert.ToInt64(r[0]);
                    s.UploadedTodayBytes = Convert.ToInt64(r[1]);
                    s.MatchedToday = Convert.ToInt64(r[2]);
                    s.UnmatchedToday = Convert.ToInt64(r[3]);
                    s.CorruptToday = Convert.ToInt64(r[4]);
                    s.SentToWssToday = Convert.ToInt64(r[5]);
                    s.FailedToday = Convert.ToInt64(r[6]);
                    r.NextResult();
                    if (r.Read() && !r.IsDBNull(0)) s.LastUploadAt = r.GetDateTime(0);
                }
            }
            return s;
        }

        /// <summary>Latest images (newest first). search: part of a barcode or file name, or empty.</summary>
        public List<MonitorImageRow> RecentImages(int take, string search)
        {
            bool filter = !string.IsNullOrWhiteSpace(search);
            string sql = "SELECT TOP (@Take) " + RowColumns + " FROM dbo.DWS_IMAGE_SYNC" +
                         (filter ? " WHERE FileName LIKE @Search OR Barcodes LIKE @Search OR ObjectKey LIKE @Search" : "") +
                         " ORDER BY Id DESC;";
            return ReadRows(sql, take, filter ? "%" + EscapeLike(search.Trim()) + "%" : null);
        }

        /// <summary>Failed rows and rows that are being retried, most recent first.</summary>
        public List<MonitorImageRow> Problems(int take)
        {
            string sql = "SELECT TOP (@Take) " + RowColumns + " FROM dbo.DWS_IMAGE_SYNC" +
                         " WHERE Status = 9 OR (LastError IS NOT NULL AND Status IN (0,1,2))" +
                         " ORDER BY UpdatedAt DESC;";
            return ReadRows(sql, take, null);
        }

        private const string RowColumns =
            "Id,DeviceName,FileName,CaptureTime,MatchKind,TrackId,Status,RetryCount,UploadedAt,WmsSentAt,DeletedAt,S3Url,LastError,UpdatedAt";

        private List<MonitorImageRow> ReadRows(string sql, int take, string search)
        {
            var rows = new List<MonitorImageRow>();
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            {
                cmd.Parameters.Add("@Take", SqlDbType.Int).Value = Math.Max(1, Math.Min(take, 1000));
                if (search != null) cmd.Parameters.Add("@Search", SqlDbType.NVarChar, 500).Value = search;
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        rows.Add(new MonitorImageRow
                        {
                            Id = r.GetInt64(0),
                            DeviceName = r.GetString(1),
                            FileName = r.GetString(2),
                            CaptureTime = r.IsDBNull(3) ? (DateTime?)null : r.GetDateTime(3),
                            MatchKind = (MatchKind)Convert.ToInt32(r[4]),
                            TrackId = r.IsDBNull(5) ? (long?)null : r.GetInt64(5),
                            Status = (SyncStatus)Convert.ToInt32(r[6]),
                            RetryCount = r.GetInt32(7),
                            UploadedAt = r.IsDBNull(8) ? (DateTime?)null : r.GetDateTime(8),
                            WmsSentAt = r.IsDBNull(9) ? (DateTime?)null : r.GetDateTime(9),
                            DeletedAt = r.IsDBNull(10) ? (DateTime?)null : r.GetDateTime(10),
                            S3Url = r.IsDBNull(11) ? null : r.GetString(11),
                            LastError = r.IsDBNull(12) ? null : r.GetString(12),
                            UpdatedAt = r.GetDateTime(13)
                        });
                    }
                }
            }
            return rows;
        }

        private static string EscapeLike(string value)
        {
            return value.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
        }

        private SqlConnection Open()
        {
            var conn = new SqlConnection(connectionString);
            conn.Open();
            return conn;
        }

        private static SqlCommand Command(SqlConnection conn, string sql)
        {
            return new SqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
        }
    }
}
