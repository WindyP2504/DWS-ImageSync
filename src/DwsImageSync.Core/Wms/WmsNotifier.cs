using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DwsImageSync
{
    /// <summary>
    /// One parcel as WSS API-2 receives it. Weight/size are the raw WCS_TRACK values
    /// (gram and mm from the DWS), the same units the old WCS measurement call sent.
    /// </summary>
    public sealed class ParcelImagePayload
    {
        public long TrackId { get; set; }
        /// <summary>WCS_TRACK.BARCODE: the parcel_code WSS chose in API-1.</summary>
        public string Barcode { get; set; }
        /// <summary>Every code in the image file name (audit only, not sent).</summary>
        public IReadOnlyList<string> Barcodes { get; set; }
        public int? Weight { get; set; }
        public int? Length { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public int? Volume { get; set; }
        public string Device { get; set; }
        public DateTime? CaptureTime { get; set; }
        /// <summary>Local time sent as measurement_time_in_ms.</summary>
        public DateTime? MeasurementTime { get; set; }
        /// <summary>The image that triggered this send.</summary>
        public string ImageUrl { get; set; }
        /// <summary>Every uploaded image of this parcel, ImageUrl included.</summary>
        public IReadOnlyList<string> Urls { get; set; }
    }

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

    /// <summary>WSS answered, but not with flag "1".</summary>
    public sealed class WmsRejectedException : Exception
    {
        public WmsRejectedException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// WSS API-2 "Send parcel measurement": POST /wss/api/v1/parcel/measurement
    /// {parcel_code, measurement_time_in_ms, weight, height, width, length, urls[]}.
    /// </summary>
    public sealed class WssMeasurementClient : IWmsImageNotifier, IDisposable
    {
        private readonly WmsSettings settings;
        private readonly ILog log;
        private readonly HttpClient http;

        public WssMeasurementClient(WmsSettings settings, ILog log)
        {
            this.settings = settings;
            this.log = log ?? new NullLog();
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            // UseCookies=false: otherwise HttpClient drops a configured "Cookie" header.
            http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds)
            };
        }

        public bool IsEnabled { get { return true; } }

        public void Send(ParcelImagePayload payload)
        {
            string json = BuildJson(payload);
            log.Info("WMS", "POST TrackId " + payload.TrackId + " >>> " + json);
            using (var request = new HttpRequestMessage(HttpMethod.Post, settings.Url))
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                foreach (var header in settings.Headers)
                {
                    if (!string.IsNullOrWhiteSpace(header.Key))
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value ?? "");
                }

                HttpResponseMessage response;
                try
                {
                    response = http.SendAsync(request).GetAwaiter().GetResult();
                }
                catch (TaskCanceledException)
                {
                    throw new TimeoutException("WSS did not answer within " + settings.TimeoutSeconds + " s.");
                }

                using (response)
                {
                    string body = response.Content == null ? "" : response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    log.Info("WMS", "RESPONSE TrackId " + payload.TrackId + " HTTP " + (int)response.StatusCode + " >>> " + Shorten(body, 1000));
                    CheckResponse((int)response.StatusCode, body);
                }
            }
        }

        public static string BuildJson(ParcelImagePayload payload)
        {
            var body = new JObject
            {
                ["parcel_code"] = payload.Barcode ?? "",
                ["measurement_time_in_ms"] = ToUnixMilliseconds(payload.MeasurementTime ?? DateTime.Now),
                ["weight"] = Dimension(payload.Weight),
                ["height"] = Dimension(payload.Height),
                ["width"] = Dimension(payload.Width),
                ["length"] = Dimension(payload.Length),
                ["urls"] = new JArray((payload.Urls ?? new List<string>()).Cast<object>().ToArray())
            };
            return body.ToString(Formatting.None);
        }

        /// <summary>WSS rejects 0 ("height must larger than 0"): a missing or &lt;= 0 weight / size is sent as 1.</summary>
        public static int Dimension(int? value)
        {
            return value.HasValue && value.Value > 0 ? value.Value : 1;
        }

        /// <summary>Local wall-clock time (as stored by SQL/WCS) to Unix epoch milliseconds.</summary>
        public static long ToUnixMilliseconds(DateTime localTime)
        {
            DateTime local = localTime.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(localTime, DateTimeKind.Local)
                : localTime;
            return new DateTimeOffset(local).ToUnixTimeMilliseconds();
        }

        /// <summary>
        /// 2xx is required. A JSON body with "flag" must have flag "1" (as in API-1);
        /// a 2xx body without a flag is accepted.
        /// </summary>
        public static void CheckResponse(int statusCode, string body)
        {
            if (statusCode < 200 || statusCode >= 300)
                throw new WebException("WSS HTTP " + statusCode + ": " + Shorten(body, 300));
            if (string.IsNullOrWhiteSpace(body)) return;

            JObject json;
            try
            {
                json = JToken.Parse(body) as JObject;
            }
            catch (JsonException)
            {
                return;
            }
            if (json == null || json["flag"] == null) return;

            string flag = Convert.ToString(json["flag"], CultureInfo.InvariantCulture).Trim();
            if (flag != "1")
            {
                string message = json["msg"] == null ? "" : json["msg"].ToString();
                throw new WmsRejectedException("WSS flag[" + flag + "] " + message);
            }
        }

        private static string Shorten(string text, int max)
        {
            text = text ?? "";
            return text.Length <= max ? text : text.Substring(0, max) + "...";
        }

        public void Dispose()
        {
            http.Dispose();
        }
    }

    /// <summary>Uploaded → Done. Sends matched images of real parcels to WSS when a notifier is configured.</summary>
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
                Close(record, false);
                return;
            }

            try
            {
                long trackId = record.TrackId.Value;
                TrackInfo track = ctx.Tracks.Get(trackId);
                if (track == null)
                {
                    ctx.Log.Warn("WMS", "TrackId " + trackId + " no longer exists in WCS_TRACK/WCS_TRACK_HIS; not sent: " + record.FileName);
                    ctx.Repository.MarkDone(record, false, ctx.Now);
                    return;
                }
                if (ctx.Settings.Wms.IsSkippedBarcode(track.Barcode))
                {
                    ctx.Log.Info("WMS", "TrackId " + trackId + " has no parcel code (" + track.Barcode + "); not sent: " + record.FileName);
                    Close(record, false);
                    return;
                }

                List<string> urls = ctx.Repository.UploadedUrlsForTrack(trackId);
                if (!string.IsNullOrEmpty(record.S3Url) && !urls.Contains(record.S3Url)) urls.Add(record.S3Url);

                ctx.Wms.Send(new ParcelImagePayload
                {
                    TrackId = trackId,
                    Barcode = track.Barcode,
                    Barcodes = (record.Barcodes ?? string.Empty).Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToList(),
                    Weight = track.Weight,
                    Length = track.Length,
                    Width = track.Width,
                    Height = track.Height,
                    Volume = track.Volume,
                    Device = record.DeviceName,
                    CaptureTime = record.CaptureTime,
                    MeasurementTime = MeasurementTime(record, track),
                    ImageUrl = record.S3Url,
                    Urls = urls
                });
                Close(record, true);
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
                    ctx.Log.Warn("WMS", "Send failed for TrackId " + record.TrackId + " (attempt " + retry + "), retry in " +
                                        delay.TotalSeconds + "s: " + ex.Message);
                }
            }
        }

        /// <summary>Done; a matched parcel is also moved to WCS_TRACK_HIS (the PLC sends no CONFIRM).</summary>
        private void Close(ImageRecord record, bool sentToWms)
        {
            if (!ctx.Settings.Archive.MoveTrackOnDone || record.MatchKind != MatchKind.Matched || !record.TrackId.HasValue)
            {
                ctx.Repository.MarkDone(record, sentToWms, ctx.Now);
                return;
            }
            int moved;
            DateTime now = ctx.Now;
            if (ctx.Repository.MarkDoneAndArchive(record, sentToWms, now, ctx.Archiver,
                    now.AddSeconds(-ctx.Settings.Archive.UnsentGraceSeconds), out moved) && moved > 0)
                ctx.Log.Info("ARCHIVE", "TrackId " + record.TrackId + " moved to WCS_TRACK_HIS (" +
                                        (sentToWms ? "image sent to WSS" : "image done") + ")");
        }

        private DateTime? MeasurementTime(ImageRecord record, TrackInfo track)
        {
            DateTime? capture = record.CaptureTime.HasValue
                ? record.CaptureTime.Value.AddSeconds(ctx.Settings.Matching.DwsClockOffsetSeconds)
                : (DateTime?)null;
            bool preferCapture = string.Equals(ctx.Settings.Wms.MeasurementTime, "ImageCaptureTime", StringComparison.OrdinalIgnoreCase);
            return preferCapture ? capture ?? track.CreateTime : track.CreateTime ?? capture;
        }
    }
}
