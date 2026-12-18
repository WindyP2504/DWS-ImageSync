using System;
using System.Globalization;

namespace DwsImageSync
{
    /// <summary>One status line per interval, e.g.
    /// "realtime waiting 0 | backfill waiting 200 (150 MB) | uploaded 85 in 60s (12.4 MB/s) | on disk 312450 files / 248.1 GB, ETA ~5h33m | failed 0 | today: uploaded 4210, unmatched 12, corrupt 1"</summary>
    public sealed class SummaryReporter
    {
        private readonly SyncContext ctx;
        private DateTime last;

        public SummaryReporter(SyncContext ctx)
        {
            this.ctx = ctx;
            last = ctx.Now;
        }

        public void Report()
        {
            DateTime now = ctx.Now;
            SyncSummary s = ctx.Repository.GetSummary(now, last);
            double seconds = Math.Max(1, (now - last).TotalSeconds);
            last = now;

            double rate = s.UploadedBytesLastInterval / seconds; // bytes per second
            string line = string.Format(CultureInfo.InvariantCulture,
                "realtime waiting {0} | backfill waiting {1} ({2}) | uploaded {3} in {4:0}s ({5}/s)",
                s.RealtimeWaiting, s.BackfillWaiting, Size(s.BackfillWaitingBytes), s.UploadedLastInterval, seconds, Size((long)rate));

            long files, bytes;
            DateTime at;
            if (ctx.Disk.TryGet(out files, out bytes, out at))
            {
                line += string.Format(CultureInfo.InvariantCulture, " | on disk {0} files / {1}", files, Size(bytes));
                if (rate > 0 && bytes > 0) line += ", ETA ~" + Duration(TimeSpan.FromSeconds(bytes / rate));
            }

            line += string.Format(CultureInfo.InvariantCulture,
                " | uploaded not yet deleted {0} | failed {1} | today: uploaded {2}, unmatched {3}, corrupt {4}",
                s.UploadedNotDeleted, s.Failed, s.UploadedToday, s.UnmatchedToday, s.CorruptToday);
            ctx.Log.Info("SUMMARY", line);
        }

        public static string Size(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            if (bytes >= 1L << 10) return (bytes / (double)(1L << 10)).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            return bytes + " B";
        }

        private static string Duration(TimeSpan span)
        {
            if (span.TotalDays >= 1) return ((int)span.TotalDays) + "d" + span.Hours + "h";
            if (span.TotalHours >= 1) return ((int)span.TotalHours) + "h" + span.Minutes.ToString("00") + "m";
            return Math.Max(1, (int)span.TotalMinutes) + "m";
        }
    }
}
