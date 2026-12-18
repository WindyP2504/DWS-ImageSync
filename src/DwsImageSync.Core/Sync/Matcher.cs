using System;
using System.IO;
using System.Linq;

namespace DwsImageSync
{
    /// <summary>
    /// New → ReadyToUpload. Decides Matched (TrackId found), Unmatched (NoRead, bad name,
    /// parcel not found) or Corrupt (truncated / unknown image data).
    /// Realtime images wait up to Matching.RealtimeTimeoutMinutes for the parcel row,
    /// because the image can arrive before WCS writes it.
    /// </summary>
    public sealed class Matcher
    {
        private readonly SyncContext ctx;

        public Matcher(SyncContext ctx)
        {
            this.ctx = ctx;
        }

        public int RunOnce()
        {
            DateTime now = ctx.Now;
            var batch = ctx.Repository.ClaimForMatch(50, now, TimeSpan.FromMinutes(5));
            foreach (ImageRecord record in batch) Process(record);
            return batch.Count;
        }

        private void Process(ImageRecord record)
        {
            DateTime now = ctx.Now;
            if (!File.Exists(record.FilePath))
            {
                ctx.Repository.MarkMissing(record, "File disappeared before upload.", now);
                ctx.KnownFiles.Remove(record.FilePath);
                ctx.Log.Warn("MATCH", "File disappeared before upload: " + record.FilePath);
                return;
            }

            ImageCheckResult check;
            try
            {
                check = ImageIntegrity.Check(record.FilePath);
            }
            catch (IOException ex)
            {
                ctx.Repository.RescheduleMatch(record, now.AddSeconds(ctx.Settings.Matching.RetryIntervalSeconds), "Cannot read file: " + ex.Message, now);
                return;
            }

            if (check != ImageCheckResult.Ok)
            {
                ctx.Repository.SaveMatch(record, MatchKind.Corrupt, null, now);
                ctx.Log.Warn("MATCH", "Image " + check + " (will upload to corrupt/): " + record.FileName);
                return;
            }

            ParsedImageName parsed = ImageFileName.Parse(record.FileName);
            if (!parsed.IsValid || parsed.IsNoRead || parsed.Barcodes.Count == 0 || !parsed.CaptureTime.HasValue)
            {
                ctx.Repository.SaveMatch(record, MatchKind.Unmatched, null, now);
                return;
            }

            TrackInfo track;
            try
            {
                DateTime dwsTime = parsed.CaptureTime.Value.AddSeconds(ctx.Settings.Matching.DwsClockOffsetSeconds);
                track = ctx.Tracks.Find(parsed.Barcodes, dwsTime, TimeSpan.FromSeconds(ctx.Settings.Matching.WindowSeconds),
                    ctx.Settings.DeviceFor(record.DwsIp).TrackDwsCode);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                ctx.Log.Error("MATCH", "Parcel lookup failed for " + record.FileName, ex);
                ctx.Repository.RescheduleMatch(record, now.AddSeconds(ctx.Settings.Matching.RetryIntervalSeconds), "Lookup failed: " + ex.Message, now);
                return;
            }

            if (track != null)
            {
                ctx.Repository.SaveMatch(record, MatchKind.Matched, track.Id, now);
                return;
            }

            bool keepWaiting = !record.IsBackfill &&
                               now - record.CreatedAt < TimeSpan.FromMinutes(ctx.Settings.Matching.RealtimeTimeoutMinutes);
            if (keepWaiting)
            {
                ctx.Repository.RescheduleMatch(record, now.AddSeconds(ctx.Settings.Matching.RetryIntervalSeconds),
                    "Parcel not in WCS yet.", now);
            }
            else
            {
                ctx.Repository.SaveMatch(record, MatchKind.Unmatched, null, now);
                ctx.Log.Info("MATCH", "No WCS parcel for " + string.Join("+", parsed.Barcodes.ToArray()) +
                                      " near " + parsed.CaptureTime.Value.ToString("yyyy-MM-dd HH:mm:ss") + " (will upload to unmatched/)");
            }
        }
    }
}
