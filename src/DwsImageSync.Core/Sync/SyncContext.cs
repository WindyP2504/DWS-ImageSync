using System;
using System.Collections.Generic;

namespace DwsImageSync
{
    /// <summary>Shared services for all workers.</summary>
    public sealed class SyncContext
    {
        public SyncContext(AppSettings settings, ILog log, SyncRepository repository, ITrackLookup tracks,
            IObjectStore store, IWmsImageNotifier wms, Func<DateTime> clock)
        {
            Settings = settings;
            Log = log;
            Repository = repository;
            Tracks = tracks;
            Store = store;
            Wms = wms;
            Clock = clock ?? (() => DateTime.Now);
            KnownFiles = new KnownFileSet();
            Archiver = new TrackArchiver(settings.ConnectionString, settings.Archive);
        }

        public AppSettings Settings { get; }
        public ILog Log { get; }
        public SyncRepository Repository { get; }
        public ITrackLookup Tracks { get; }
        public IObjectStore Store { get; }
        public IWmsImageNotifier Wms { get; }
        public Func<DateTime> Clock { get; }
        public KnownFileSet KnownFiles { get; }
        public TrackArchiver Archiver { get; }
        public DiskStats Disk { get; } = new DiskStats();

        /// <summary>
        /// Current time truncated to whole milliseconds: DWS_IMAGE_SYNC stores DATETIME2(3), which
        /// would otherwise round a value up and make "now" rows look slightly in the future.
        /// </summary>
        public DateTime Now { get { return Scanner.TruncateToMilliseconds(Clock()); } }
    }

    /// <summary>Paths registered in the DB whose files are still on disk (avoids a DB call per file per scan).</summary>
    public sealed class KnownFileSet
    {
        private readonly object sync = new object();
        private HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public void Reset(HashSet<string> loaded)
        {
            lock (sync) paths = new HashSet<string>(loaded, StringComparer.OrdinalIgnoreCase);
        }

        public bool Contains(string path) { lock (sync) return paths.Contains(path); }
        public void Add(string path) { lock (sync) paths.Add(path); }
        public void Remove(string path) { lock (sync) paths.Remove(path); }
        public int Count { get { lock (sync) return paths.Count; } }
    }

    public sealed class DiskStats
    {
        private readonly object sync = new object();
        private long files;
        private long bytes;
        private DateTime? measuredAt;

        public void Set(long fileCount, long byteCount, DateTime at)
        {
            lock (sync)
            {
                files = fileCount;
                bytes = byteCount;
                measuredAt = at;
            }
        }

        public bool TryGet(out long fileCount, out long byteCount, out DateTime at)
        {
            lock (sync)
            {
                fileCount = files;
                byteCount = bytes;
                at = measuredAt ?? DateTime.MinValue;
                return measuredAt.HasValue;
            }
        }
    }
}
