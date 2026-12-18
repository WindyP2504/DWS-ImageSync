using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DwsImageSync
{
    /// <summary>
    /// Finds finished image files and registers them in DWS_IMAGE_SYNC.
    /// Recent folders (today and yesterday) are scanned every few seconds.
    /// Older folders (backfill) are registered oldest first, only while fewer than
    /// Upload.BackfillMaxPending old images are waiting, so a 3-month backlog does not
    /// flood the table or delay new images.
    /// </summary>
    public sealed class Scanner
    {
        private readonly SyncContext ctx;
        private readonly HashSet<string> completedBackfillFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> warnedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public Scanner(SyncContext ctx)
        {
            this.ctx = ctx;
        }

        /// <summary>Registers new files in today's and yesterday's folders. Returns the number registered.</summary>
        public int ScanRecent()
        {
            DateTime now = ctx.Now;
            int registered = 0;
            foreach (DayFolder folder in ImageFolder.ListDayFolders(ctx.Settings.ImageRoot).Where(f => f.Date >= now.Date.AddDays(-1)))
            {
                registered += RegisterFolder(folder, now, int.MaxValue);
            }
            return registered;
        }

        /// <summary>Registers old files, oldest folder first, up to the pending budget.</summary>
        public int ScanBackfill()
        {
            if (ctx.Settings.Upload.BackfillWorkers == 0) return 0;
            int budget = ctx.Settings.Upload.BackfillMaxPending - ctx.Repository.CountPendingBackfill();
            if (budget <= 0) return 0;

            DateTime now = ctx.Now;
            DateTime? from = ctx.Settings.BackfillFromDate();
            int registered = 0;
            foreach (DayFolder folder in ImageFolder.ListDayFolders(ctx.Settings.ImageRoot))
            {
                if (folder.Date >= now.Date.AddDays(-1)) break; // recent folders belong to ScanRecent
                if (from.HasValue && folder.Date < from.Value) continue;
                if (completedBackfillFolders.Contains(folder.Path)) continue;

                int before = registered;
                int left = budget - registered;
                registered += RegisterFolder(folder, now, left);
                if (registered - before < left)
                {
                    // Every file of this folder is registered; skip it until restart.
                    completedBackfillFolders.Add(folder.Path);
                }
                if (registered >= budget) break;
            }
            return registered;
        }

        /// <summary>Counts images still on disk (for the summary/ETA). Can take a few seconds on a large backlog.</summary>
        public void MeasureDisk()
        {
            long files = 0, bytes = 0;
            foreach (DayFolder folder in ImageFolder.ListDayFolders(ctx.Settings.ImageRoot))
            {
                foreach (FileInfo file in ImageFolder.ImageFiles(folder, ctx.Settings.Scan.Extensions))
                {
                    files++;
                    bytes += file.Length;
                }
            }
            ctx.Disk.Set(files, bytes, ctx.Now);
        }

        private int RegisterFolder(DayFolder folder, DateTime now, int limit)
        {
            int registered = 0;
            if (limit <= 0) return 0;
            DeviceSettings device = ctx.Settings.DeviceFor(folder.DwsIp);
            TimeSpan minAge = TimeSpan.FromSeconds(ctx.Settings.Scan.MinFileAgeSeconds);
            TimeSpan realtimeAge = TimeSpan.FromHours(ctx.Settings.Scan.RealtimeMaxAgeHours);

            foreach (FileInfo file in ImageFolder.ImageFiles(folder, ctx.Settings.Scan.Extensions))
            {
                if (ctx.KnownFiles.Contains(file.FullName)) continue;
                DateTime writeTime;
                long length;
                try
                {
                    file.Refresh();
                    if (!file.Exists) continue;
                    writeTime = file.LastWriteTime;
                    length = file.Length;
                }
                catch (IOException)
                {
                    continue;
                }
                if (now - writeTime < minAge) continue; // give the writer a moment
                if (file.FullName.Length > 400)
                {
                    WarnOnce(file.FullName, "Path longer than 400 characters, skipped: " + file.FullName);
                    continue;
                }

                ParsedImageName parsed = ImageFileName.Parse(file.Name);
                var record = new ImageRecord
                {
                    FilePath = file.FullName,
                    FileName = file.Name,
                    DwsIp = folder.DwsIp,
                    DeviceName = device.Name,
                    FolderDate = folder.Date,
                    FileSize = length,
                    FileWriteTime = TruncateToMilliseconds(writeTime),
                    Barcodes = parsed.IsValid ? string.Join("|", parsed.Barcodes) : null,
                    CaptureTime = parsed.CaptureTime,
                    IsBackfill = folder.Date < now.Date.AddDays(-1) || now - writeTime > realtimeAge
                };

                if (ctx.Repository.Register(record, now))
                {
                    registered++;
                    if (!parsed.IsValid) ctx.Log.Warn("SCAN", "Name does not match <barcodes>_<yyyyMMddHHmmss>: " + file.Name);
                }
                ctx.KnownFiles.Add(file.FullName);
                if (registered >= limit) break;
            }
            return registered;
        }

        private void WarnOnce(string key, string message)
        {
            if (warnedPaths.Add(key)) ctx.Log.Warn("SCAN", message);
        }

        /// <summary>DATETIME2(3) keeps milliseconds only; compare like-for-like before deleting.</summary>
        public static DateTime TruncateToMilliseconds(DateTime value)
        {
            return new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, value.Kind);
        }
    }
}
