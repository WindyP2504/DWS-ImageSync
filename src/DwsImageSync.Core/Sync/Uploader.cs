using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace DwsImageSync
{
    /// <summary>
    /// ReadyToUpload → Uploaded. Upload with Content-MD5, then HEAD the object and compare
    /// size and ETag before the row is marked Uploaded. Failures keep the file and retry
    /// with backoff; after Upload.MaxRetries the row becomes Failed (file kept).
    /// </summary>
    public sealed class Uploader
    {
        private readonly SyncContext ctx;
        private readonly WorkLane lane;
        private readonly ByteRateLimiter limiter;
        private readonly TimeWindow window;

        public Uploader(SyncContext ctx, WorkLane lane, ByteRateLimiter limiter)
        {
            this.ctx = ctx;
            this.lane = lane;
            this.limiter = limiter;
            window = lane == WorkLane.Backfill ? TimeWindow.Parse(ctx.Settings.Upload.BackfillWindow) : TimeWindow.Always;
        }

        public bool IsWindowOpen { get { return window.IsOpen(ctx.Now); } }

        /// <summary>Uploads at most one image. Returns false when there was nothing to do.</summary>
        public bool RunOnce(CancellationToken token)
        {
            if (!IsWindowOpen) return false;
            TimeSpan claimFor = TimeSpan.FromSeconds(ctx.Settings.S3.TimeoutSeconds * 3 + 60);
            var batch = ctx.Repository.ClaimForUpload(lane, 1, ctx.Now, claimFor);
            if (batch.Count == 0) return false;
            Process(batch[0], token);
            return true;
        }

        /// <summary>
        /// Matched: "&lt;BARCODE&gt;.jpg", the parcel barcode in WCS (the code WSS returned).
        /// More images of the parcel get _2, _3 (numbered by Id, so a retry keeps its name).
        /// If that name is already used on S3 by a different image (same code scanned again
        /// that day) the next number is taken, so nothing is overwritten.
        /// </summary>
        private string ChooseKey(ImageRecord record, string md5Hex, CancellationToken token)
        {
            // Uploaded before and queued again (file changed on disk): replace that same object.
            if (!string.IsNullOrEmpty(record.ObjectKey)) return record.ObjectKey;

            string prefix = ctx.Settings.S3.KeyPrefix;
            if (record.MatchKind == MatchKind.Matched && record.TrackId.HasValue)
            {
                TrackInfo track = ctx.Tracks.Get(record.TrackId.Value);
                string barcode = track == null ? null : (track.Barcode ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(barcode) && !ctx.Settings.Wms.IsSkippedBarcode(barcode))
                {
                    int number = ctx.Repository.ImageNumberForTrack(record);
                    for (int attempt = 0; attempt < 100; attempt++, number++)
                    {
                        string candidate = ObjectKeyBuilder.BuildForBarcode(prefix, record.DeviceName, record.KeyDay, barcode, number, record.FileName);
                        StoredObjectInfo existing = ctx.Store.Head(candidate, token);
                        if (existing == null) return candidate;
                        string etag = (existing.ETag ?? string.Empty).Trim('"');
                        if (string.Equals(etag, md5Hex, StringComparison.OrdinalIgnoreCase)) return candidate; // our own earlier upload
                    }
                    ctx.Log.Warn("UPLOAD", "No free name for barcode " + barcode + ", using the original file name: " + record.FileName);
                }
            }
            return ObjectKeyBuilder.Build(prefix, record.MatchKind, record.DeviceName, record.KeyDay, record.TrackId, record.FileName);
        }

        private void Process(ImageRecord record, CancellationToken token)
        {
            DateTime now = ctx.Now;
            var file = new FileInfo(record.FilePath);
            if (!file.Exists)
            {
                ctx.Repository.MarkMissing(record, "File disappeared before upload.", now);
                ctx.KnownFiles.Remove(record.FilePath);
                ctx.Log.Warn("UPLOAD", "File disappeared before upload: " + record.FilePath);
                return;
            }

            string key = null;
            try
            {
                long size = file.Length;
                DateTime writeTime = Scanner.TruncateToMilliseconds(file.LastWriteTime);
                byte[] md5 = ComputeMd5(record.FilePath);
                string md5Hex = ToHex(md5);

                key = ChooseKey(record, md5Hex, token);
                string contentType = ImageIntegrity.ContentType(Path.GetExtension(record.FileName));

                if (lane == WorkLane.Backfill) limiter.Acquire(size, token);
                token.ThrowIfCancellationRequested();

                ctx.Store.Put(key, record.FilePath, contentType, md5, token);

                if (ctx.Settings.S3.VerifyAfterUpload)
                {
                    StoredObjectInfo stored = ctx.Store.Head(key, token);
                    if (stored == null) throw new IOException("Object not found right after upload: " + key);
                    if (stored.Length != size)
                        throw new IOException("Size on S3 " + stored.Length + " differs from local " + size + ": " + key);
                    string etag = (stored.ETag ?? string.Empty).Trim('"');
                    if (ctx.Settings.S3.VerifyETag && etag.Length > 0 && etag.IndexOf('-') < 0 &&
                        !string.Equals(etag, md5Hex, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("ETag " + etag + " differs from MD5 " + md5Hex + ": " + key);
                }

                string url = ObjectKeyBuilder.Url(ctx.Settings.S3.LinkBase(), key);
                if (!ctx.Repository.MarkUploaded(record, size, writeTime, md5Hex, key, url, ctx.Now))
                {
                    ctx.Log.Warn("UPLOAD", "Claim lost while uploading (another worker took over): " + record.FileName);
                    return;
                }

                if (ctx.Settings.Measurement.UpdateImageUrlsJson && record.MatchKind == MatchKind.Matched && record.TrackId.HasValue)
                {
                    try
                    {
                        ctx.Tracks.AppendMeasurementImageUrl(record.TrackId.Value, url);
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException))
                    {
                        ctx.Log.Error("UPLOAD", "Could not write ImageUrlsJson for TrackId " + record.TrackId, ex);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                ctx.Repository.Release(record, ctx.Now, "Stopped during upload.", ctx.Now);
                throw;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                int retry = record.RetryCount + 1;
                string error = ex.GetType().Name + ": " + ex.Message;
                if (retry >= ctx.Settings.Upload.MaxRetries)
                {
                    ctx.Repository.MarkFailed(record, "Gave up after " + retry + " attempts. " + error, ctx.Now);
                    ctx.Log.Error("UPLOAD", "FAILED (file kept for manual review): " + record.FilePath, ex);
                }
                else
                {
                    TimeSpan delay = Backoff.Delay(retry);
                    ctx.Repository.ScheduleRetry(record, retry, ctx.Now + delay, error, ctx.Now);
                    ctx.Log.Warn("UPLOAD", "Attempt " + retry + " failed, retry in " + delay.TotalSeconds + "s: " +
                                           record.FileName + " | " + error);
                }
            }
        }

        internal static byte[] ComputeMd5(string path)
        {
            using (var md5 = MD5.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan))
            {
                return md5.ComputeHash(stream);
            }
        }

        internal static string ToHex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
