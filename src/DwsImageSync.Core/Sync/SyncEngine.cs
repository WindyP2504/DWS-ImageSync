using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DwsImageSync
{
    /// <summary>
    /// Runs the loops on background threads:
    /// scan → match → upload (realtime + backfill lanes) → WMS → cleanup, plus a summary log.
    /// Every loop survives SQL/S3/network errors: it logs, waits and tries again.
    /// </summary>
    public sealed class SyncEngine : IDisposable
    {
        private readonly SyncContext ctx;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly List<Thread> threads = new List<Thread>();
        private readonly Scanner scanner;
        private readonly ByteRateLimiter backfillLimiter;

        public SyncEngine(SyncContext ctx)
        {
            this.ctx = ctx;
            scanner = new Scanner(ctx);
            backfillLimiter = new ByteRateLimiter(ctx.Settings.Upload.BackfillMaxMBps);
        }

        public void Start()
        {
            StartThread("startup", StartupAndRun);
        }

        /// <summary>Waits until SQL, S3 and the image folder are reachable, then starts all loops.</summary>
        private void StartupAndRun()
        {
            CancellationToken token = stop.Token;
            int attempt = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!Directory.Exists(ctx.Settings.ImageRoot))
                        throw new DirectoryNotFoundException("ImageRoot not found: " + ctx.Settings.ImageRoot);
                    ctx.Repository.VerifySchema();
                    if (ctx.Settings.Archive.AnyEnabled) ctx.Archiver.VerifySchema();
                    ctx.Store.CheckAccess(token);
                    int released = ctx.Repository.ReleaseAllClaims();
                    ctx.KnownFiles.Reset(ctx.Repository.LoadActivePaths());
                    ctx.Log.Info("START", "Ready. Root=" + ctx.Settings.ImageRoot + ", bucket=" + ctx.Settings.S3.Bucket +
                                          ", active rows=" + ctx.KnownFiles.Count + ", released claims=" + released +
                                          ", backfill workers=" + ctx.Settings.Upload.BackfillWorkers +
                                          ", backfill window=" + TimeWindow.Parse(ctx.Settings.Upload.BackfillWindow) +
                                          ", backfill limit=" + (ctx.Settings.Upload.BackfillMaxMBps > 0 ? ctx.Settings.Upload.BackfillMaxMBps + " MB/s" : "none") +
                                          ", delete after upload=" + ctx.Settings.Cleanup.DeleteLocalAfterUpload);
                    break;
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    if (token.IsCancellationRequested) return;
                    attempt++;
                    TimeSpan delay = TimeSpan.FromSeconds(Math.Min(60, 10 * attempt));
                    ctx.Log.Error("START", "Not ready (attempt " + attempt + "), retry in " + delay.TotalSeconds + "s", ex);
                    token.WaitHandle.WaitOne(delay);
                }
            }
            if (token.IsCancellationRequested) return;

            StartLoop("scan", TimeSpan.FromSeconds(ctx.Settings.Scan.IntervalSeconds), () => scanner.ScanRecent() > 0);
            StartLoop("scan-backfill", TimeSpan.FromSeconds(ctx.Settings.Scan.BackfillScanIntervalSeconds), () => scanner.ScanBackfill() > 0);
            StartLoop("disk-stats", TimeSpan.FromMinutes(Math.Max(1, ctx.Settings.Scan.DiskStatsIntervalMinutes)), () => { scanner.MeasureDisk(); return false; });

            var matcher = new Matcher(ctx);
            StartLoop("match", TimeSpan.FromSeconds(2), () => matcher.RunOnce() > 0);

            for (int i = 0; i < ctx.Settings.Upload.RealtimeWorkers; i++)
            {
                var uploader = new Uploader(ctx, WorkLane.Realtime, backfillLimiter);
                StartLoop("upload-rt-" + (i + 1), TimeSpan.FromSeconds(2), () => uploader.RunOnce(token));
            }
            for (int i = 0; i < ctx.Settings.Upload.BackfillWorkers; i++)
            {
                var uploader = new Uploader(ctx, WorkLane.Backfill, backfillLimiter);
                StartLoop("upload-bf-" + (i + 1), TimeSpan.FromSeconds(5), () => uploader.RunOnce(token));
            }

            var wms = new WmsSender(ctx);
            StartLoop("wms", TimeSpan.FromSeconds(3), () => wms.RunOnce() > 0);
            if (ctx.Settings.Archive.StaleTrackHours > 0)
            {
                StartLoop("archive", TimeSpan.FromSeconds(ctx.Settings.Archive.IntervalSeconds), () =>
                {
                    int moved = ctx.Archiver.ArchiveStale(ctx.Now);
                    if (moved > 0)
                        ctx.Log.Info("ARCHIVE", moved + " parcel(s) older than " + ctx.Settings.Archive.StaleTrackHours +
                                                "h without a pending image moved to WCS_TRACK_HIS");
                    return moved >= ctx.Settings.Archive.BatchSize;
                });
            }
            var cleanup = new Cleanup(ctx);
            StartLoop("cleanup", TimeSpan.FromSeconds(3), () => cleanup.RunOnce() > 0);

            var summary = new SummaryReporter(ctx);
            StartLoop("summary", TimeSpan.FromSeconds(ctx.Settings.Log.SummaryIntervalSeconds), () => { summary.Report(); return false; });
        }

        /// <summary>
        /// Runs <paramref name="iteration"/> repeatedly. When it returns true (did work) the next
        /// iteration starts at once; otherwise the loop sleeps for <paramref name="idle"/>.
        /// </summary>
        private void StartLoop(string name, TimeSpan idle, Func<bool> iteration)
        {
            CancellationToken token = stop.Token;
            StartThread(name, () =>
            {
                int errors = 0;
                while (!token.IsCancellationRequested)
                {
                    bool busy;
                    try
                    {
                        busy = iteration();
                        errors = 0;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException))
                    {
                        errors++;
                        ctx.Log.Error(name.ToUpperInvariant(), "Loop error #" + errors + ", continuing after a pause", ex);
                        token.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Min(60, 5 * errors)));
                        continue;
                    }
                    if (!busy) token.WaitHandle.WaitOne(idle);
                }
            });
        }

        private void StartThread(string name, ThreadStart body)
        {
            var thread = new Thread(body) { IsBackground = true, Name = "DwsImageSync-" + name };
            lock (threads) threads.Add(thread);
            thread.Start();
        }

        public void Stop(TimeSpan wait)
        {
            if (stop.IsCancellationRequested) return;
            ctx.Log.Info("STOP", "Stopping...");
            stop.Cancel();
            DateTime deadline = DateTime.UtcNow + wait;
            Thread[] copy;
            lock (threads) copy = threads.ToArray();
            foreach (Thread thread in copy)
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                if (left < TimeSpan.Zero || !thread.Join(left))
                    ctx.Log.Warn("STOP", thread.Name + " did not stop in time; its claim will expire and be retried.");
            }
            ctx.Log.Info("STOP", "Stopped.");
        }

        public void Dispose()
        {
            Stop(TimeSpan.FromSeconds(30));
            stop.Dispose();
        }
    }
}
