using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;

namespace DwsImageSync
{
    /// <summary>
    /// All access to dbo.DWS_IMAGE_SYNC. Every state change after a claim is guarded by
    /// ClaimToken, so a worker whose claim expired cannot overwrite newer work.
    /// </summary>
    public sealed class SyncRepository
    {
        private const string Table = "dbo.DWS_IMAGE_SYNC";
        private const int CommandTimeoutSeconds = 30;
        private readonly string connectionString;

        private const string Columns =
            "Id,FilePath,FileName,DwsIp,DeviceName,FolderDate,FileSize,FileWriteTime,Barcodes,CaptureTime,IsBackfill," +
            "MatchKind,TrackId,Status,MatchAttempts,RetryCount,NextAttemptAt,ClaimToken,FileMd5,ObjectKey,S3Url," +
            "LastError,CreatedAt,UploadedAt,DeletedAt";

        public SyncRepository(string connectionString)
        {
            this.connectionString = connectionString;
        }

        // ---------------------------------------------------------------- startup

        /// <summary>Throws with a clear message when sql/01_DWS_IMAGE_SYNC.sql was not run.</summary>
        public void VerifySchema()
        {
            const string sql = @"
SELECT CASE WHEN OBJECT_ID(N'dbo.DWS_IMAGE_SYNC', N'U') IS NULL THEN 0 ELSE 1 END,
       CASE WHEN COL_LENGTH(N'dbo.DWS_IMAGE_SYNC', N'DeletedAt') IS NULL THEN 0 ELSE 1 END,
       CASE WHEN OBJECT_ID(N'dbo.WCS_TRACK', N'U') IS NULL THEN 0 ELSE 1 END,
       CASE WHEN OBJECT_ID(N'dbo.WCS_TRACK_HIS', N'U') IS NULL THEN 0 ELSE 1 END;";
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            using (SqlDataReader r = cmd.ExecuteReader())
            {
                r.Read();
                if (r.GetInt32(0) == 0)
                    throw new InvalidOperationException("Table dbo.DWS_IMAGE_SYNC is missing in database '" + conn.Database +
                                                        "'. Run sql/01_DWS_IMAGE_SYNC.sql first.");
                if (r.GetInt32(1) == 0)
                    throw new InvalidOperationException("dbo.DWS_IMAGE_SYNC has an old layout. Compare it with sql/01_DWS_IMAGE_SYNC.sql.");
                if (r.GetInt32(2) == 0 || r.GetInt32(3) == 0)
                    throw new InvalidOperationException("WCS_TRACK / WCS_TRACK_HIS not found in database '" + conn.Database +
                                                        "'. ConnectionString must point to the WCS database.");
            }
        }

        /// <summary>Single instance: claims left by a crashed run can be released at startup.</summary>
        public int ReleaseAllClaims()
        {
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, "UPDATE " + Table + " SET ClaimToken=NULL, ClaimUntil=NULL WHERE ClaimToken IS NOT NULL;"))
            {
                return cmd.ExecuteNonQuery();
            }
        }

        public HashSet<string> LoadActivePaths()
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, "SELECT FilePath FROM " + Table + " WHERE DeletedAt IS NULL;"))
            using (SqlDataReader r = cmd.ExecuteReader())
            {
                while (r.Read()) paths.Add(r.GetString(0));
            }
            return paths;
        }

        // ---------------------------------------------------------------- registration

        /// <summary>Returns false when the path is already registered and still on disk.</summary>
        public bool Register(ImageRecord record, DateTime now)
        {
            const string sql = @"
INSERT INTO dbo.DWS_IMAGE_SYNC
    (FilePath,FileName,DwsIp,DeviceName,FolderDate,FileSize,FileWriteTime,Barcodes,CaptureTime,IsBackfill,
     MatchKind,Status,NextAttemptAt,CreatedAt,UpdatedAt)
SELECT @FilePath,@FileName,@DwsIp,@DeviceName,@FolderDate,@FileSize,@FileWriteTime,@Barcodes,@CaptureTime,@IsBackfill,
       0,0,@Now,@Now,@Now
WHERE NOT EXISTS (SELECT 1 FROM dbo.DWS_IMAGE_SYNC WITH (UPDLOCK, HOLDLOCK)
                  WHERE FilePath=@FilePath AND DeletedAt IS NULL);";
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            {
                cmd.Parameters.Add("@FilePath", SqlDbType.NVarChar, 400).Value = record.FilePath;
                cmd.Parameters.Add("@FileName", SqlDbType.NVarChar, 260).Value = record.FileName;
                cmd.Parameters.Add("@DwsIp", SqlDbType.VarChar, 45).Value = record.DwsIp;
                cmd.Parameters.Add("@DeviceName", SqlDbType.VarChar, 40).Value = record.DeviceName;
                cmd.Parameters.Add("@FolderDate", SqlDbType.Date).Value = record.FolderDate.Date;
                cmd.Parameters.Add("@FileSize", SqlDbType.BigInt).Value = record.FileSize;
                cmd.Parameters.Add("@FileWriteTime", SqlDbType.DateTime2).Value = record.FileWriteTime;
                cmd.Parameters.Add("@Barcodes", SqlDbType.NVarChar, 400).Value = (object)Truncate(record.Barcodes, 400) ?? DBNull.Value;
                cmd.Parameters.Add("@CaptureTime", SqlDbType.DateTime2).Value = (object)record.CaptureTime ?? DBNull.Value;
                cmd.Parameters.Add("@IsBackfill", SqlDbType.Bit).Value = record.IsBackfill;
                cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = now;
                try
                {
                    return cmd.ExecuteNonQuery() == 1;
                }
                catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
                {
                    return false;
                }
            }
        }

        /// <summary>Backfill rows not uploaded yet; the scanner stops registering old files above a limit.</summary>
        public int CountPendingBackfill()
        {
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, "SELECT COUNT(*) FROM " + Table + " WHERE Status IN (0,1) AND IsBackfill=1 AND DeletedAt IS NULL;"))
            {
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
        }

        // ---------------------------------------------------------------- claims

        public List<ImageRecord> ClaimForMatch(int take, DateTime now, TimeSpan claimFor)
        {
            return Claim("Status=0", "IsBackfill, Id", take, now, claimFor);
        }

        public List<ImageRecord> ClaimForUpload(WorkLane lane, int take, DateTime now, TimeSpan claimFor)
        {
            return lane == WorkLane.Realtime
                ? Claim("Status=1 AND IsBackfill=0", "Id", take, now, claimFor)
                : Claim("Status=1 AND IsBackfill=1", "FolderDate, Id", take, now, claimFor);
        }

        public List<ImageRecord> ClaimForWms(int take, DateTime now, TimeSpan claimFor)
        {
            // The local file may already be deleted; WMS only needs the S3 link.
            return Claim("Status=2", "IsBackfill, Id", take, now, claimFor, true);
        }

        /// <summary>S3 links of every uploaded image matched to this parcel, oldest first.</summary>
        /// <summary>1 for the first matched image of this parcel (by Id), 2 for the second ... Stable across retries.</summary>
        public int ImageNumberForTrack(ImageRecord record)
        {
            if (!record.TrackId.HasValue) return 1;
            const string sql = @"SELECT COUNT(*) FROM dbo.DWS_IMAGE_SYNC WHERE TrackId=@TrackId AND MatchKind=1 AND Id<@Id;";
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            {
                cmd.Parameters.Add("@TrackId", SqlDbType.BigInt).Value = record.TrackId.Value;
                cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = record.Id;
                return Convert.ToInt32(cmd.ExecuteScalar()) + 1;
            }
        }

        public List<string> UploadedUrlsForTrack(long trackId)
        {
            const string sql = @"
SELECT S3Url FROM dbo.DWS_IMAGE_SYNC
WHERE TrackId=@TrackId AND MatchKind=1 AND UploadedAt IS NOT NULL AND S3Url IS NOT NULL
ORDER BY CaptureTime, Id;";
            var urls = new List<string>();
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            {
                cmd.Parameters.Add("@TrackId", SqlDbType.BigInt).Value = trackId;
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        string url = r.GetString(0);
                        if (!urls.Contains(url)) urls.Add(url);
                    }
                }
            }
            return urls;
        }

        public List<ImageRecord> ClaimForCleanup(int take, DateTime now, TimeSpan claimFor)
        {
            // Also rows whose upload succeeded but WMS gave up (Status 9 with UploadedAt).
            return Claim("(Status IN (2,3) OR (Status=9 AND UploadedAt IS NOT NULL))", "Id", take, now, claimFor);
        }

        private List<ImageRecord> Claim(string where, string orderBy, int take, DateTime now, TimeSpan claimFor,
            bool includeDeleted = false)
        {
            string sql = @"
WITH q AS (
    SELECT TOP (@Take) *
    FROM dbo.DWS_IMAGE_SYNC WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE " + where + (includeDeleted ? "" : " AND DeletedAt IS NULL") + @"
      AND NextAttemptAt <= @Now
      AND (ClaimUntil IS NULL OR ClaimUntil < @Now)
    ORDER BY " + orderBy + @"
)
UPDATE q SET ClaimToken=@Token, ClaimUntil=@ClaimUntil
OUTPUT " + Prefixed("inserted.") + ";";
            var list = new List<ImageRecord>();
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            {
                cmd.Parameters.Add("@Take", SqlDbType.Int).Value = take;
                cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = now;
                cmd.Parameters.Add("@Token", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
                cmd.Parameters.Add("@ClaimUntil", SqlDbType.DateTime2).Value = now + claimFor;
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    while (r.Read()) list.Add(Map(r));
                }
            }
            list.Sort((a, b) => a.Id.CompareTo(b.Id));
            return list;
        }

        // ---------------------------------------------------------------- state changes

        public bool SaveMatch(ImageRecord record, MatchKind kind, long? trackId, DateTime now)
        {
            return Update(record, now,
                "Status=1, MatchKind=@Kind, TrackId=@TrackId, MatchAttempts=MatchAttempts+1, NextAttemptAt=@Now, LastError=NULL",
                p =>
                {
                    p.Add("@Kind", SqlDbType.TinyInt).Value = (byte)kind;
                    p.Add("@TrackId", SqlDbType.BigInt).Value = (object)trackId ?? DBNull.Value;
                });
        }

        public bool RescheduleMatch(ImageRecord record, DateTime nextAttempt, string error, DateTime now)
        {
            return Update(record, now,
                "MatchAttempts=MatchAttempts+1, NextAttemptAt=@Next, LastError=@Error",
                p =>
                {
                    p.Add("@Next", SqlDbType.DateTime2).Value = nextAttempt;
                    p.Add("@Error", SqlDbType.NVarChar, 1000).Value = (object)Truncate(error, 1000) ?? DBNull.Value;
                });
        }

        public bool MarkUploaded(ImageRecord record, long fileSize, DateTime fileWriteTime, string md5, string objectKey, string url, DateTime now)
        {
            return Update(record, now,
                "Status=2, RetryCount=0, FileSize=@FileSize, FileWriteTime=@FileWriteTime, FileMd5=@Md5, ObjectKey=@Key, S3Url=@Url, " +
                "UploadedAt=@Now, NextAttemptAt=@Now, LastError=NULL",
                p =>
                {
                    p.Add("@FileSize", SqlDbType.BigInt).Value = fileSize;
                    p.Add("@FileWriteTime", SqlDbType.DateTime2).Value = fileWriteTime;
                    p.Add("@Md5", SqlDbType.Char, 32).Value = md5;
                    p.Add("@Key", SqlDbType.NVarChar, 700).Value = objectKey;
                    p.Add("@Url", SqlDbType.NVarChar, 1000).Value = url;
                });
        }

        /// <summary>Keeps the current status and schedules another attempt.</summary>
        public bool ScheduleRetry(ImageRecord record, int retryCount, DateTime nextAttempt, string error, DateTime now)
        {
            return Update(record, now,
                "RetryCount=@Retry, NextAttemptAt=@Next, LastError=@Error",
                p =>
                {
                    p.Add("@Retry", SqlDbType.Int).Value = retryCount;
                    p.Add("@Next", SqlDbType.DateTime2).Value = nextAttempt;
                    p.Add("@Error", SqlDbType.NVarChar, 1000).Value = (object)Truncate(error, 1000) ?? DBNull.Value;
                });
        }

        /// <summary>Gives up automatic processing; the local file is kept for manual review.</summary>
        public bool MarkFailed(ImageRecord record, string error, DateTime now)
        {
            return Update(record, now,
                "Status=9, LastError=@Error",
                p => p.Add("@Error", SqlDbType.NVarChar, 1000).Value = (object)Truncate(error, 1000) ?? DBNull.Value);
        }

        /// <summary>The file vanished before upload; the row is closed so the path can be reused.</summary>
        public bool MarkMissing(ImageRecord record, string error, DateTime now)
        {
            return Update(record, now,
                "Status=9, DeletedAt=@Now, LastError=@Error",
                p => p.Add("@Error", SqlDbType.NVarChar, 1000).Value = (object)Truncate(error, 1000) ?? DBNull.Value);
        }

        public bool MarkDone(ImageRecord record, bool sentToWms, DateTime now)
        {
            return Update(record, now,
                "Status=3, RetryCount=0, NextAttemptAt=@Now, LastError=NULL, WmsSentAt=" + (sentToWms ? "@Now" : "NULL"),
                null);
        }

        /// <summary>
        /// MarkDone plus, in the same transaction, moving the matched parcel from WCS_TRACK to
        /// WCS_TRACK_HIS. The parcel moves only when WCS has finished with it: SEND_STATUS=1
        /// (response sent to the PLC), or SEND_STATUS 0/NULL created before
        /// <paramref name="unsentBefore"/> (WCS gave up before recording the response).
        /// Returns false when the claim was lost; <paramref name="moved"/> is 0 when the parcel
        /// was already in WCS_TRACK_HIS, still busy in WCS, or locked by WCS right now.
        /// </summary>
        public bool MarkDoneAndArchive(ImageRecord record, bool sentToWms, DateTime now, TrackArchiver archiver,
            DateTime unsentBefore, out int moved)
        {
            moved = 0;
            if (!record.ClaimToken.HasValue) throw new InvalidOperationException("Record " + record.Id + " is not claimed.");
            if (!record.TrackId.HasValue) throw new InvalidOperationException("Record " + record.Id + " has no TrackId.");
            using (SqlConnection conn = Open())
            {
                string sql = @"
SET XACT_ABORT ON; SET NOCOUNT ON;
BEGIN TRAN;
UPDATE " + Table + @"
SET Status=3, RetryCount=0, NextAttemptAt=@Now, LastError=NULL, WmsSentAt=" + (sentToWms ? "@Now" : "NULL") + @",
    ClaimToken=NULL, ClaimUntil=NULL, UpdatedAt=@Now
WHERE Id=@Id AND ClaimToken=@Token;
IF @@ROWCOUNT <> 1
BEGIN
    ROLLBACK;
    SELECT CAST(-1 AS INT);
    RETURN;
END" + archiver.MoveSql(conn,
                    "t.Id=@TrackId AND (t.SEND_STATUS=1 OR (ISNULL(t.SEND_STATUS,0)=0 AND t.CREATE_TIME<=@UnsentBefore))") + @"
COMMIT;
SELECT @Moved;";
                using (var cmd = Command(conn, sql))
                {
                    cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = record.Id;
                    cmd.Parameters.Add("@Token", SqlDbType.UniqueIdentifier).Value = record.ClaimToken.Value;
                    cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = now;
                    cmd.Parameters.Add("@TrackId", SqlDbType.BigInt).Value = record.TrackId.Value;
                    cmd.Parameters.Add("@UnsentBefore", SqlDbType.DateTime2).Value = unsentBefore;
                    cmd.Parameters.Add("@MoveTake", SqlDbType.Int).Value = 1;
                    int result = Convert.ToInt32(cmd.ExecuteScalar());
                    if (result < 0) return false;
                    moved = result;
                    record.ClaimToken = null;
                    return true;
                }
            }
        }

        public bool MarkDeleted(ImageRecord record, DateTime now)
        {
            return Update(record, now, "DeletedAt=@Now", null);
        }

        /// <summary>File changed after it was uploaded: upload it again before deleting.</summary>
        public bool RequeueUpload(ImageRecord record, string reason, DateTime now)
        {
            return Update(record, now,
                "Status=1, NextAttemptAt=@Now, LastError=@Error",
                p => p.Add("@Error", SqlDbType.NVarChar, 1000).Value = (object)Truncate(reason, 1000) ?? DBNull.Value);
        }

        public bool Release(ImageRecord record, DateTime nextAttempt, string error, DateTime now)
        {
            return Update(record, now,
                "NextAttemptAt=@Next, LastError=@Error",
                p =>
                {
                    p.Add("@Next", SqlDbType.DateTime2).Value = nextAttempt;
                    p.Add("@Error", SqlDbType.NVarChar, 1000).Value = (object)Truncate(error, 1000) ?? DBNull.Value;
                });
        }

        private bool Update(ImageRecord record, DateTime now, string setClause, Action<SqlParameterCollection> addParameters)
        {
            if (!record.ClaimToken.HasValue) throw new InvalidOperationException("Record " + record.Id + " is not claimed.");
            string sql = "UPDATE " + Table + " SET " + setClause +
                         ", ClaimToken=NULL, ClaimUntil=NULL, UpdatedAt=@Now WHERE Id=@Id AND ClaimToken=@Token;";
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            {
                cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = record.Id;
                cmd.Parameters.Add("@Token", SqlDbType.UniqueIdentifier).Value = record.ClaimToken.Value;
                cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = now;
                if (addParameters != null) addParameters(cmd.Parameters);
                bool updated = cmd.ExecuteNonQuery() == 1;
                if (updated) record.ClaimToken = null;
                return updated;
            }
        }

        // ---------------------------------------------------------------- reporting

        public SyncSummary GetSummary(DateTime now, DateTime since)
        {
            const string sql = @"
SELECT
    ISNULL(SUM(CASE WHEN Status IN (0,1) AND IsBackfill=0 THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status IN (0,1) AND IsBackfill=1 THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status IN (0,1) AND IsBackfill=1 THEN FileSize ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status IN (2,3) THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN Status=9 THEN 1 ELSE 0 END),0)
FROM dbo.DWS_IMAGE_SYNC WHERE DeletedAt IS NULL;

SELECT
    ISNULL(SUM(CASE WHEN UploadedAt >= @Since THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN UploadedAt >= @Since THEN FileSize ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN UploadedAt >= @Today THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN UploadedAt >= @Today AND MatchKind=2 THEN 1 ELSE 0 END),0),
    ISNULL(SUM(CASE WHEN UploadedAt >= @Today AND MatchKind=3 THEN 1 ELSE 0 END),0)
FROM dbo.DWS_IMAGE_SYNC WHERE UploadedAt >= @From;";
            var s = new SyncSummary();
            using (SqlConnection conn = Open())
            using (var cmd = Command(conn, sql))
            {
                DateTime today = now.Date;
                cmd.Parameters.Add("@Since", SqlDbType.DateTime2).Value = since;
                cmd.Parameters.Add("@Today", SqlDbType.DateTime2).Value = today;
                cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = since < today ? since : today;
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    r.Read();
                    s.RealtimeWaiting = Convert.ToInt64(r[0]);
                    s.BackfillWaiting = Convert.ToInt64(r[1]);
                    s.BackfillWaitingBytes = Convert.ToInt64(r[2]);
                    s.UploadedNotDeleted = Convert.ToInt64(r[3]);
                    s.Failed = Convert.ToInt64(r[4]);
                    r.NextResult();
                    r.Read();
                    s.UploadedLastInterval = Convert.ToInt64(r[0]);
                    s.UploadedBytesLastInterval = Convert.ToInt64(r[1]);
                    s.UploadedToday = Convert.ToInt64(r[2]);
                    s.UnmatchedToday = Convert.ToInt64(r[3]);
                    s.CorruptToday = Convert.ToInt64(r[4]);
                }
            }
            return s;
        }

        // ---------------------------------------------------------------- helpers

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

        private static string Prefixed(string prefix)
        {
            return prefix + Columns.Replace(",", "," + prefix);
        }

        private static ImageRecord Map(SqlDataReader r)
        {
            return new ImageRecord
            {
                Id = r.GetInt64(r.GetOrdinal("Id")),
                FilePath = r.GetString(r.GetOrdinal("FilePath")),
                FileName = r.GetString(r.GetOrdinal("FileName")),
                DwsIp = r.GetString(r.GetOrdinal("DwsIp")),
                DeviceName = r.GetString(r.GetOrdinal("DeviceName")),
                FolderDate = r.GetDateTime(r.GetOrdinal("FolderDate")),
                FileSize = r.GetInt64(r.GetOrdinal("FileSize")),
                FileWriteTime = r.GetDateTime(r.GetOrdinal("FileWriteTime")),
                Barcodes = NullableString(r, "Barcodes"),
                CaptureTime = NullableDate(r, "CaptureTime"),
                IsBackfill = r.GetBoolean(r.GetOrdinal("IsBackfill")),
                MatchKind = (MatchKind)r.GetByte(r.GetOrdinal("MatchKind")),
                TrackId = r.IsDBNull(r.GetOrdinal("TrackId")) ? (long?)null : r.GetInt64(r.GetOrdinal("TrackId")),
                Status = (SyncStatus)r.GetByte(r.GetOrdinal("Status")),
                MatchAttempts = r.GetInt32(r.GetOrdinal("MatchAttempts")),
                RetryCount = r.GetInt32(r.GetOrdinal("RetryCount")),
                NextAttemptAt = r.GetDateTime(r.GetOrdinal("NextAttemptAt")),
                ClaimToken = r.IsDBNull(r.GetOrdinal("ClaimToken")) ? (Guid?)null : r.GetGuid(r.GetOrdinal("ClaimToken")),
                FileMd5 = NullableString(r, "FileMd5"),
                ObjectKey = NullableString(r, "ObjectKey"),
                S3Url = NullableString(r, "S3Url"),
                LastError = NullableString(r, "LastError"),
                CreatedAt = r.GetDateTime(r.GetOrdinal("CreatedAt")),
                UploadedAt = NullableDate(r, "UploadedAt"),
                DeletedAt = NullableDate(r, "DeletedAt")
            };
        }

        private static string NullableString(SqlDataReader r, string column)
        {
            int i = r.GetOrdinal(column);
            return r.IsDBNull(i) ? null : r.GetString(i);
        }

        private static DateTime? NullableDate(SqlDataReader r, string column)
        {
            int i = r.GetOrdinal(column);
            return r.IsDBNull(i) ? (DateTime?)null : r.GetDateTime(i);
        }

        internal static string Truncate(string value, int max)
        {
            if (value == null) return null;
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }
}
