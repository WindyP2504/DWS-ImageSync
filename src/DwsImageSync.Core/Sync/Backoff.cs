using System;
using System.Threading;

namespace DwsImageSync
{
    public static class Backoff
    {
        private static readonly int[] Seconds = { 10, 30, 60, 120, 300, 600, 1800 };

        /// <summary>Delay before attempt number <paramref name="retryCount"/> (1-based): 10s, 30s, 1m, 2m, 5m, 10m, then 30m.</summary>
        public static TimeSpan Delay(int retryCount)
        {
            int index = Math.Max(0, Math.Min(retryCount - 1, Seconds.Length - 1));
            return TimeSpan.FromSeconds(Seconds[index]);
        }
    }

    /// <summary>Shared bandwidth cap: each caller reserves a time slot proportional to its bytes.</summary>
    public sealed class ByteRateLimiter
    {
        private readonly object sync = new object();
        private readonly double bytesPerSecond;
        private DateTime nextFree = DateTime.MinValue;

        public ByteRateLimiter(double megabytesPerSecond)
        {
            bytesPerSecond = megabytesPerSecond * 1024 * 1024;
        }

        public bool Enabled { get { return bytesPerSecond > 0; } }

        public void Acquire(long bytes, CancellationToken token)
        {
            if (!Enabled || bytes <= 0) return;
            DateTime start;
            lock (sync)
            {
                DateTime now = DateTime.UtcNow;
                start = nextFree > now ? nextFree : now;
                nextFree = start.AddSeconds(bytes / bytesPerSecond);
            }
            TimeSpan wait = start - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) token.WaitHandle.WaitOne(wait);
        }
    }
}
