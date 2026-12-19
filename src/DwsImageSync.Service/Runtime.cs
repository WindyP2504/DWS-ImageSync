using System;

namespace DwsImageSync.Service
{
    /// <summary>Everything a running instance needs, built from appsettings.json.</summary>
    internal sealed class Runtime : IDisposable
    {
        private Runtime(AppSettings settings, ILog log, SyncContext context, SyncEngine engine, IObjectStore store, IWmsImageNotifier wms)
        {
            Wms = wms;
            Settings = settings;
            Log = log;
            Context = context;
            Engine = engine;
            Store = store;
        }

        public AppSettings Settings { get; }
        public ILog Log { get; }
        public SyncContext Context { get; }
        public SyncEngine Engine { get; }
        private IObjectStore Store { get; }
        private IWmsImageNotifier Wms { get; }

        public static Runtime Create(string settingsPath, bool echoToConsole)
        {
            AppSettings settings = AppSettings.Load(settingsPath);
            var log = new FileLog(settings.ResolvePath(settings.Log.Folder), settings.Log.RetentionDays, echoToConsole);
            string keySource;
            S3Credentials credentials = SecretStore.Resolve(settings, out keySource);
            var store = new S3ObjectStore(settings.S3, credentials);
            IWmsImageNotifier wms = settings.Wms.IsMeasurement
                ? (IWmsImageNotifier)new WssMeasurementClient(settings.Wms, log)
                : new NoOpWmsNotifier();
            var context = new SyncContext(settings, log, new SyncRepository(settings.ConnectionString),
                new SqlTrackLookup(settings.ConnectionString), store, wms, null);
            log.Info("START", "DwsImageSync " + typeof(Runtime).Assembly.GetName().Version + " using " + settingsPath);
            log.Info("START", "S3 key from " + keySource);
            log.Info("START", settings.Wms.IsMeasurement
                ? "WMS: Measurement API " + settings.Wms.Url + (settings.Wms.SendBackfill ? " (backfill included)" : " (realtime only)")
                : "WMS: off (Mode None)");
            return new Runtime(settings, log, context, new SyncEngine(context), store, wms);
        }

        public void Dispose()
        {
            Engine.Dispose();
            Store.Dispose();
            var disposable = Wms as IDisposable;
            if (disposable != null) disposable.Dispose();
        }
    }
}
