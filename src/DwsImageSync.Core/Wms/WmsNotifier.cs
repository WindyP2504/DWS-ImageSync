using System;
using System.Collections.Generic;
using System.Linq;

namespace DwsImageSync
{
    /// <summary>What WMS will receive for one parcel image. Units are the raw WCS_TRACK values.</summary>
    public sealed class ParcelImagePayload
    {
        public long TrackId { get; set; }
        public string Barcode { get; set; }
        public IReadOnlyList<string> Barcodes { get; set; }
        public int? Weight { get; set; }
        public int? Length { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public int? Volume { get; set; }
        public string Device { get; set; }
        public DateTime? CaptureTime { get; set; }
        public string ImageUrl { get; set; }
    }

    /// <summary>Extension point for the WMS API (to be specified).</summary>
    public interface IWmsImageNotifier
    {
        /// <summary>False = nothing is sent; uploaded rows are just closed.</summary>
        bool IsEnabled { get; }

        /// <summary>Throws on failure; the row is retried with backoff.</summary>
        void Send(ParcelImagePayload payload);
    }

    public sealed class NoOpWmsNotifier : IWmsImageNotifier
    {
        public bool IsEnabled { get { return false; } }

        public void Send(ParcelImagePayload payload)
        {
        }
    }

    /// <summary>Uploaded → Done. Sends matched realtime images to WMS when a notifier is configured.</summary>
    public sealed class WmsSender
    {
        private readonly SyncContext ctx;

        public WmsSender(SyncContext ctx)
        {
            this.ctx = ctx;
        }

        public int RunOnce()
        {
            var batch = ctx.Repository.ClaimForWms(50, ctx.Now, TimeSpan.FromMinutes(5));
            foreach (ImageRecord record in batch) Process(record);
            return batch.Count;
        }

        private void Process(ImageRecord record)
        {
            bool wanted = ctx.Wms.IsEnabled &&
                          record.MatchKind == MatchKind.Matched && record.TrackId.HasValue &&
                          (!record.IsBackfill || ctx.Settings.Wms.SendBackfill);
            if (!wanted)
            {
                ctx.Repository.MarkDone(record, false, ctx.Now);
                return;
            }

            try
            {
                TrackInfo track = ctx.Tracks.Get(record.TrackId.Value);
                ctx.Wms.Send(new ParcelImagePayload
                {
                    TrackId = record.TrackId.Value,
                    Barcode = track != null ? track.Barcode : null,
                    Barcodes = (record.Barcodes ?? string.Empty).Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToList(),
                    Weight = track != null ? track.Weight : null,
                    Length = track != null ? track.Length : null,
                    Width = track != null ? track.Width : null,
                    Height = track != null ? track.Height : null,
                    Volume = track != null ? track.Volume : null,
                    Device = record.DeviceName,
                    CaptureTime = record.CaptureTime,
                    ImageUrl = record.S3Url
                });
                ctx.Repository.MarkDone(record, true, ctx.Now);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                int retry = record.RetryCount + 1;
                if (retry >= ctx.Settings.Wms.MaxRetries)
                {
                    ctx.Repository.MarkFailed(record, "WMS gave up after " + retry + " attempts: " + ex.Message, ctx.Now);
                    ctx.Log.Error("WMS", "FAILED for TrackId " + record.TrackId, ex);
                }
                else
                {
                    TimeSpan delay = Backoff.Delay(retry);
                    ctx.Repository.ScheduleRetry(record, retry, ctx.Now + delay, "WMS: " + ex.Message, ctx.Now);
                    ctx.Log.Warn("WMS", "Send failed (attempt " + retry + "), retry in " + delay.TotalSeconds + "s: " + ex.Message);
                }
            }
        }
    }
}
