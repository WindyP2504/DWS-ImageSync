using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DwsImageSync
{
    public sealed class DryRunOptions
    {
        public DateTime? From { get; set; }
        public DateTime? To { get; set; }
        public int Limit { get; set; } = int.MaxValue;
        public string ReportPath { get; set; }
        /// <summary>Skip the WCS lookup (no SQL needed): only name parsing and image checks.</summary>
        public bool NoDatabase { get; set; }
    }

    public sealed class DryRunResult
    {
        public int Files;
        public long Bytes;
        public int Matched;
        public int Unmatched;
        public int NoRead;
        public int BadName;
        public int Corrupt;
        public int LookupErrors;
        public readonly List<double> MatchDeltaSeconds = new List<double>();
    }

    /// <summary>
    /// Reads the image folders and reports what the service would do, without writing to
    /// SQL, uploading or deleting anything. Writes one CSV line per file.
    /// </summary>
    public static class DryRun
    {
        public static DryRunResult Run(AppSettings settings, ITrackLookup lookup, DryRunOptions options, ILog log)
        {
            var result = new DryRunResult();
            string reportPath = options.ReportPath ?? settings.ResolvePath("dry-run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".csv");
            using (var csv = new StreamWriter(reportPath, false, new UTF8Encoding(true)))
            {
                csv.WriteLine("Folder,FileName,SizeBytes,Device,Barcodes,CaptureTime,ImageCheck,Result,TrackId,TrackBarcode,TrackCreateTime,DeltaSeconds,ObjectKey");
                foreach (DayFolder folder in ImageFolder.ListDayFolders(settings.ImageRoot))
                {
                    if (options.From.HasValue && folder.Date < options.From.Value.Date) continue;
                    if (options.To.HasValue && folder.Date > options.To.Value.Date) continue;
                    DeviceSettings device = settings.DeviceFor(folder.DwsIp);

                    foreach (FileInfo file in ImageFolder.ImageFiles(folder, settings.Scan.Extensions))
                    {
                        if (result.Files >= options.Limit) break;
                        result.Files++;
                        result.Bytes += file.Length;

                        ParsedImageName parsed = ImageFileName.Parse(file.Name);
                        ImageCheckResult check;
                        try
                        {
                            check = ImageIntegrity.Check(file.FullName);
                        }
                        catch (IOException)
                        {
                            check = ImageCheckResult.Truncated;
                        }

                        MatchKind kind;
                        string outcome;
                        TrackInfo track = null;
                        double? delta = null;
                        if (check != ImageCheckResult.Ok)
                        {
                            kind = MatchKind.Corrupt;
                            outcome = "Corrupt";
                            result.Corrupt++;
                        }
                        else if (!parsed.IsValid)
                        {
                            kind = MatchKind.Unmatched;
                            outcome = "BadName";
                            result.BadName++;
                        }
                        else if (parsed.IsNoRead)
                        {
                            kind = MatchKind.Unmatched;
                            outcome = "NoRead";
                            result.NoRead++;
                        }
                        else if (options.NoDatabase)
                        {
                            kind = MatchKind.Unmatched;
                            outcome = "NotChecked";
                        }
                        else
                        {
                            try
                            {
                                DateTime t = parsed.CaptureTime.Value.AddSeconds(settings.Matching.DwsClockOffsetSeconds);
                                track = lookup.Find(parsed.Barcodes, t, TimeSpan.FromSeconds(settings.Matching.WindowSeconds), device.TrackDwsCode);
                                if (track != null && track.CreateTime.HasValue) delta = (track.CreateTime.Value - t).TotalSeconds;
                            }
                            catch (Exception ex) when (!(ex is OutOfMemoryException))
                            {
                                result.LookupErrors++;
                                log.Error("DRYRUN", "Lookup failed for " + file.Name, ex);
                            }
                            if (track != null)
                            {
                                kind = MatchKind.Matched;
                                outcome = "Matched";
                                result.Matched++;
                                if (delta.HasValue) result.MatchDeltaSeconds.Add(delta.Value);
                            }
                            else
                            {
                                kind = MatchKind.Unmatched;
                                outcome = "Unmatched";
                                result.Unmatched++;
                            }
                        }

                        DateTime keyDay = (parsed.CaptureTime ?? folder.Date).Date;
                        string key = kind == MatchKind.Matched && track != null && !string.IsNullOrWhiteSpace(track.Barcode) &&
                                     !settings.Wms.IsSkippedBarcode(track.Barcode.Trim())
                            ? ObjectKeyBuilder.BuildForBarcode(settings.S3.KeyPrefix, device.Name, keyDay, track.Barcode, 1, file.Name)
                            : ObjectKeyBuilder.Build(settings.S3.KeyPrefix, kind, device.Name, keyDay, track != null ? track.Id : (long?)null, file.Name);
                        csv.WriteLine(string.Join(",", new[]
                        {
                            Csv(folder.DwsIp + "/" + folder.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                            Csv(file.Name),
                            file.Length.ToString(CultureInfo.InvariantCulture),
                            Csv(device.Name),
                            Csv(string.Join("+", parsed.Barcodes)),
                            parsed.CaptureTime.HasValue ? parsed.CaptureTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "",
                            check.ToString(),
                            outcome,
                            track != null ? track.Id.ToString(CultureInfo.InvariantCulture) : "",
                            Csv(track != null ? track.Barcode : ""),
                            track != null && track.CreateTime.HasValue ? track.CreateTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "",
                            delta.HasValue ? delta.Value.ToString("0", CultureInfo.InvariantCulture) : "",
                            Csv(key)
                        }));
                    }
                    if (result.Files >= options.Limit) break;
                }
            }
            options.ReportPath = reportPath;
            return result;
        }

        public static string Describe(DryRunResult r)
        {
            var sb = new StringBuilder();
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Files: {0} ({1})", r.Files, SummaryReporter.Size(r.Bytes)));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  Matched   : {0}", r.Matched));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  Unmatched : {0}", r.Unmatched));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  NoRead    : {0}", r.NoRead));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  Bad name  : {0}", r.BadName));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  Corrupt   : {0}", r.Corrupt));
            if (r.LookupErrors > 0) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  Lookup errors: {0}", r.LookupErrors));
            if (r.MatchDeltaSeconds.Count > 0)
            {
                List<double> sorted = r.MatchDeltaSeconds.OrderBy(d => d).ToList();
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  WCS CREATE_TIME minus file-name time: min {0:0}s, median {1:0}s, max {2:0}s (set Matching.DwsClockOffsetSeconds to the median if it is far from 0)",
                    sorted.First(), sorted[sorted.Count / 2], sorted.Last()));
            }
            return sb.ToString();
        }

        private static string Csv(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            if (value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0) return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
