using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace DwsImageSync
{
    public interface ITrackLookup
    {
        /// <summary>Closest WCS parcel with one of the barcodes, created within +/- window of the capture time.</summary>
        TrackInfo Find(IReadOnlyList<string> barcodes, DateTime captureTime, TimeSpan window, string dwsCode);

        TrackInfo Get(long trackId);

        bool AppendMeasurementImageUrl(long trackId, string url);
    }

    /// <summary>
    /// Read-only lookup in WCS_TRACK and WCS_TRACK_HIS. A barcode matches when it equals
    /// BARCODE (the code WCS chose after asking WMS) or is one of the codes DWS sent,
    /// stored as "B1|B2|B3" in WCS_PARCEL_FRAME.RequestParcelCode.
    /// </summary>
    public sealed class SqlTrackLookup : ITrackLookup
    {
        private readonly string connectionString;
        private bool? hasFrameTable;
        private bool? hasDwsCode;

        public SqlTrackLookup(string connectionString)
        {
            this.connectionString = connectionString;
        }

        public TrackInfo Find(IReadOnlyList<string> barcodes, DateTime captureTime, TimeSpan window, string dwsCode)
        {
            List<string> codes = (barcodes ?? new string[0]).Where(c => !string.IsNullOrWhiteSpace(c)).Take(ImageFileName.MaxBarcodes).ToList();
            if (codes.Count == 0) return null;

            using (SqlConnection conn = Open())
            {
                DetectSchema(conn);
                bool useDwsCode = !string.IsNullOrWhiteSpace(dwsCode) && hasDwsCode == true;
                string dwsColumn = hasDwsCode == true ? "DWS_CODE" : "CAST(NULL AS VARCHAR(20))";

                var match = new StringBuilder();
                using (var cmd = new SqlCommand { Connection = conn, CommandTimeout = 30 })
                {
                    var inList = new List<string>();
                    for (int i = 0; i < codes.Count; i++)
                    {
                        string p = "@c" + i;
                        inList.Add(p);
                        cmd.Parameters.Add(p, SqlDbType.VarChar, 100).Value = codes[i];
                    }
                    match.Append("x.BARCODE IN (").Append(string.Join(",", inList)).Append(")");
                    if (hasFrameTable == true)
                    {
                        for (int i = 0; i < codes.Count; i++)
                        {
                            string p = "@l" + i;
                            match.Append(" OR ('|' + f.RequestParcelCode + '|') LIKE ").Append(p).Append(" ESCAPE '\\'");
                            cmd.Parameters.Add(p, SqlDbType.VarChar, 220).Value = "%|" + EscapeLike(codes[i]) + "|%";
                        }
                    }

                    cmd.CommandText = @"
SELECT TOP (1) x.Id, x.BARCODE, x.WEIGHT, x.VOLUME, x.LENGTH, x.WIDTH, x.HEIGHT, x.DwsCode, x.CREATE_TIME, x.Src
FROM (
    SELECT Id, BARCODE, WEIGHT, VOLUME, LENGTH, WIDTH, HEIGHT, " + dwsColumn + @" AS DwsCode, CREATE_TIME, 'TRACK' AS Src
    FROM dbo.WCS_TRACK WHERE CREATE_TIME BETWEEN @From AND @To
    UNION ALL
    SELECT Id, BARCODE, WEIGHT, VOLUME, LENGTH, WIDTH, HEIGHT, " + dwsColumn + @", CREATE_TIME, 'HIS'
    FROM dbo.WCS_TRACK_HIS WHERE CREATE_TIME BETWEEN @From AND @To
) AS x
" + (hasFrameTable == true ? "LEFT JOIN dbo.WCS_PARCEL_FRAME AS f ON f.TrackId = x.Id" : "") + @"
WHERE (" + match + @")" + (useDwsCode ? " AND RTRIM(x.DwsCode) = @DwsCode" : "") + @"
ORDER BY ABS(DATEDIFF(SECOND, x.CREATE_TIME, @T)), x.Id DESC;";
                    cmd.Parameters.Add("@From", SqlDbType.DateTime).Value = captureTime - window;
                    cmd.Parameters.Add("@To", SqlDbType.DateTime).Value = captureTime + window;
                    cmd.Parameters.Add("@T", SqlDbType.DateTime).Value = captureTime;
                    if (useDwsCode) cmd.Parameters.Add("@DwsCode", SqlDbType.VarChar, 20).Value = dwsCode.Trim();

                    using (SqlDataReader r = cmd.ExecuteReader())
                    {
                        return r.Read() ? Map(r) : null;
                    }
                }
            }
        }

        public TrackInfo Get(long trackId)
        {
            using (SqlConnection conn = Open())
            {
                DetectSchema(conn);
                string dwsColumn = hasDwsCode == true ? "DWS_CODE" : "CAST(NULL AS VARCHAR(20))";
                string sql = @"
SELECT TOP (1) Id, BARCODE, WEIGHT, VOLUME, LENGTH, WIDTH, HEIGHT, DwsCode, CREATE_TIME, Src FROM (
    SELECT Id, BARCODE, WEIGHT, VOLUME, LENGTH, WIDTH, HEIGHT, " + dwsColumn + @" AS DwsCode, CREATE_TIME, 'HIS' AS Src, 0 AS Pri FROM dbo.WCS_TRACK_HIS WHERE Id=@Id
    UNION ALL
    SELECT Id, BARCODE, WEIGHT, VOLUME, LENGTH, WIDTH, HEIGHT, " + dwsColumn + @", CREATE_TIME, 'TRACK', 1 FROM dbo.WCS_TRACK WHERE Id=@Id
) AS x ORDER BY Pri;";
                using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 })
                {
                    cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = trackId;
                    using (SqlDataReader r = cmd.ExecuteReader())
                    {
                        return r.Read() ? Map(r) : null;
                    }
                }
            }
        }

        /// <summary>
        /// Appends the URL to WCS_MEASUREMENT_UPLOAD.ImageUrlsJson, but only while the
        /// measurement uploader has not claimed the row yet (as documented in WCS sql/04).
        /// Returns false when there is no such row or it was already claimed/sent.
        /// </summary>
        public bool AppendMeasurementImageUrl(long trackId, string url)
        {
            using (SqlConnection conn = Open())
            using (SqlTransaction tx = conn.BeginTransaction())
            {
                string current;
                using (var read = new SqlCommand(
                    "SELECT ImageUrlsJson FROM dbo.WCS_MEASUREMENT_UPLOAD WITH (UPDLOCK, HOLDLOCK) " +
                    "WHERE TrackId=@TrackId AND Status=0 AND ClaimToken IS NULL;", conn, tx) { CommandTimeout = 30 })
                {
                    read.Parameters.Add("@TrackId", SqlDbType.BigInt).Value = trackId;
                    object value = read.ExecuteScalar();
                    if (value == null)
                    {
                        tx.Rollback();
                        return false;
                    }
                    current = value == DBNull.Value ? null : (string)value;
                }

                JArray urls;
                try
                {
                    urls = string.IsNullOrWhiteSpace(current) ? new JArray() : JArray.Parse(current);
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    urls = new JArray();
                }
                if (!urls.Any(t => string.Equals((string)t, url, StringComparison.Ordinal))) urls.Add(url);

                using (var write = new SqlCommand(
                    "UPDATE dbo.WCS_MEASUREMENT_UPLOAD SET ImageUrlsJson=@Json WHERE TrackId=@TrackId AND Status=0 AND ClaimToken IS NULL;",
                    conn, tx) { CommandTimeout = 30 })
                {
                    write.Parameters.Add("@TrackId", SqlDbType.BigInt).Value = trackId;
                    write.Parameters.Add("@Json", SqlDbType.NVarChar, -1).Value = urls.ToString(Newtonsoft.Json.Formatting.None);
                    bool ok = write.ExecuteNonQuery() == 1;
                    tx.Commit();
                    return ok;
                }
            }
        }

        private void DetectSchema(SqlConnection conn)
        {
            if (hasFrameTable.HasValue && hasDwsCode.HasValue) return;
            using (var cmd = new SqlCommand(@"
SELECT CASE WHEN OBJECT_ID(N'dbo.WCS_PARCEL_FRAME', N'U') IS NOT NULL
             AND COL_LENGTH(N'dbo.WCS_PARCEL_FRAME', N'RequestParcelCode') IS NOT NULL THEN 1 ELSE 0 END,
       CASE WHEN COL_LENGTH(N'dbo.WCS_TRACK', N'DWS_CODE') IS NOT NULL
             AND COL_LENGTH(N'dbo.WCS_TRACK_HIS', N'DWS_CODE') IS NOT NULL THEN 1 ELSE 0 END;", conn))
            using (SqlDataReader r = cmd.ExecuteReader())
            {
                r.Read();
                hasFrameTable = r.GetInt32(0) == 1;
                hasDwsCode = r.GetInt32(1) == 1;
            }
        }

        private SqlConnection Open()
        {
            var conn = new SqlConnection(connectionString);
            conn.Open();
            return conn;
        }

        private static TrackInfo Map(SqlDataReader r)
        {
            return new TrackInfo
            {
                Id = Convert.ToInt64(r[0]),
                Barcode = r.IsDBNull(1) ? null : Convert.ToString(r[1]).Trim(),
                Weight = r.IsDBNull(2) ? (int?)null : Convert.ToInt32(r[2]),
                Volume = r.IsDBNull(3) ? (int?)null : Convert.ToInt32(r[3]),
                Length = r.IsDBNull(4) ? (int?)null : Convert.ToInt32(r[4]),
                Width = r.IsDBNull(5) ? (int?)null : Convert.ToInt32(r[5]),
                Height = r.IsDBNull(6) ? (int?)null : Convert.ToInt32(r[6]),
                DwsCode = r.IsDBNull(7) ? null : Convert.ToString(r[7]).Trim(),
                CreateTime = r.IsDBNull(8) ? (DateTime?)null : Convert.ToDateTime(r[8]),
                Source = Convert.ToString(r[9])
            };
        }

        private static string EscapeLike(string value)
        {
            return value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
        }
    }
}
