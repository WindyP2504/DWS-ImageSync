using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;

namespace DwsImageSync
{
    /// <summary>
    /// Moves finished parcels from WCS_TRACK to WCS_TRACK_HIS. The PLC sends no CONFIRM in this
    /// system, so a parcel counts as finished once its image is in S3 and WSS has been told
    /// (or, as a fallback, once it is older than Archive.StaleTrackHours).
    ///
    /// Same move as the WCS CONFIRM path: SEND_STATUS=2, copy with the same Id
    /// (IDENTITY_INSERT), delete from WCS_TRACK, all in one transaction. Columns are the ones
    /// both tables share, so DWS_CODE and any later column are kept.
    /// </summary>
    public sealed class TrackArchiver
    {
        private static readonly string[] RequiredColumns = { "Id", "SEND_STATUS", "CREATE_TIME" };
        private static readonly string[] SortColumns = { "ALLOC_DEST", "ACTUAL_DEST", "SORT_STATE" };

        private readonly string connectionString;
        private readonly ArchiveSettings settings;
        private readonly object sync = new object();
        private string columnList;
        private bool hisHasIdentity;

        public TrackArchiver(string connectionString, ArchiveSettings settings)
        {
            this.connectionString = connectionString;
            this.settings = settings;
        }

        public ArchiveSettings Settings { get { return settings; } }

        /// <summary>Reads the shared column list; throws when the tables cannot be archived.</summary>
        public void VerifySchema()
        {
            lock (sync)
            {
                columnList = null;
            }
            using (var conn = new SqlConnection(connectionString))
            {
                conn.Open();
                EnsureColumns(conn);
            }
        }

        /// <summary>
        /// SQL that moves WCS_TRACK rows matching <paramref name="filter"/> (alias t) and leaves the
        /// count in @Moved. It must run inside a transaction on a connection opened by the caller.
        /// </summary>
        internal string MoveSql(SqlConnection conn, string filter)
        {
            string columns = EnsureColumns(conn);
            string assumeSorted = settings.AssumeSorted
                ? ", ACTUAL_DEST=ISNULL(t.ACTUAL_DEST, t.ALLOC_DEST)," +
                  " SORT_STATE=CASE WHEN t.SORT_STATE IS NULL AND t.ALLOC_DEST IS NOT NULL THEN 1 ELSE t.SORT_STATE END"
                : "";
            string selectColumns = string.Join(",", columns.Split(',').Select(c => "t." + c));
            return @"
CREATE TABLE #Move(Id BIGINT NOT NULL PRIMARY KEY);
INSERT INTO #Move(Id)
SELECT TOP (@MoveTake) t.Id
FROM dbo.WCS_TRACK AS t WITH (UPDLOCK, READPAST, ROWLOCK)
WHERE " + filter + @"
  AND NOT EXISTS (SELECT 1 FROM dbo.WCS_TRACK_HIS AS h WHERE h.Id=t.Id)
ORDER BY t.CREATE_TIME, t.Id;
DECLARE @Moved INT = (SELECT COUNT(*) FROM #Move);
IF @Moved > 0
BEGIN
    UPDATE t SET SEND_STATUS=2" + assumeSorted + @"
    FROM dbo.WCS_TRACK AS t JOIN #Move AS m ON m.Id=t.Id;
    " + (hisHasIdentity ? "SET IDENTITY_INSERT dbo.WCS_TRACK_HIS ON;" : "") + @"
    INSERT INTO dbo.WCS_TRACK_HIS(" + columns + @")
    SELECT " + selectColumns + @" FROM dbo.WCS_TRACK AS t JOIN #Move AS m ON m.Id=t.Id;
    " + (hisHasIdentity ? "SET IDENTITY_INSERT dbo.WCS_TRACK_HIS OFF;" : "") + @"
    DELETE t FROM dbo.WCS_TRACK AS t JOIN #Move AS m ON m.Id=t.Id;
END
DROP TABLE #Move;";
        }

        /// <summary>
        /// Fallback for parcels that never get a finished image (no image, NoRead, corrupt,
        /// failed upload/WSS): moves rows older than StaleTrackHours that have no image still in
        /// progress. Returns how many were moved (at most BatchSize).
        /// </summary>
        public int ArchiveStale(DateTime now)
        {
            if (settings.StaleTrackHours <= 0) return 0;
            using (var conn = new SqlConnection(connectionString))
            {
                conn.Open();
                string sql = "SET XACT_ABORT ON; SET NOCOUNT ON; BEGIN TRAN;" +
                             MoveSql(conn,
                                 "t.CREATE_TIME < @StaleBefore AND ISNULL(t.SEND_STATUS,0) IN (0,1)" +
                                 " AND NOT EXISTS (SELECT 1 FROM dbo.DWS_IMAGE_SYNC AS s WHERE s.TrackId=t.Id AND s.Status IN (0,1,2))") +
                             " COMMIT; SELECT @Moved;";
                using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 })
                {
                    cmd.Parameters.Add("@MoveTake", SqlDbType.Int).Value = settings.BatchSize;
                    cmd.Parameters.Add("@StaleBefore", SqlDbType.DateTime2).Value = now.AddHours(-settings.StaleTrackHours);
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }
            }
        }

        private string EnsureColumns(SqlConnection conn)
        {
            lock (sync)
            {
                if (columnList != null) return columnList;

                const string sql = @"
SELECT c.name, CASE WHEN h.name IS NULL THEN 0 ELSE 1 END, c.is_computed, c.system_type_id
FROM sys.columns AS c
LEFT JOIN sys.columns AS h ON h.object_id=OBJECT_ID(N'dbo.WCS_TRACK_HIS') AND h.name=c.name AND h.is_computed=0
WHERE c.object_id=OBJECT_ID(N'dbo.WCS_TRACK')
ORDER BY c.column_id;
SELECT OBJECTPROPERTY(OBJECT_ID(N'dbo.WCS_TRACK_HIS'), 'TableHasIdentity');";
                var shared = new List<string>();
                var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool identity;
                using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 })
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        string name = r.GetString(0);
                        bool inHistory = r.GetInt32(1) == 1;
                        bool computed = r.GetBoolean(2);
                        bool rowVersion = r.GetByte(3) == 189; // timestamp/rowversion cannot be inserted
                        if (inHistory && !computed && !rowVersion)
                        {
                            shared.Add(name);
                            all.Add(name);
                        }
                    }
                    r.NextResult();
                    identity = r.Read() && !r.IsDBNull(0) && Convert.ToInt32(r.GetValue(0)) == 1;
                }

                var required = RequiredColumns.Concat(settings.AssumeSorted ? SortColumns : new string[0]);
                string[] missing = required.Where(c => !all.Contains(c)).ToArray();
                if (missing.Length > 0)
                    throw new InvalidOperationException("Cannot move parcels to WCS_TRACK_HIS: column(s) " + string.Join(", ", missing) +
                                                        " missing in WCS_TRACK or WCS_TRACK_HIS. Set Archive.MoveTrackOnDone=false and " +
                                                        "Archive.StaleTrackHours=0 to run without archiving.");

                hisHasIdentity = identity;
                columnList = string.Join(",", shared.Select(c => "[" + c.Replace("]", "]]") + "]"));
                return columnList;
            }
        }
    }
}
