using System;

namespace DwsImageSync.Service
{
    /// <summary>Everything a running instance needs, built from appsettings.json.</summary>
    internal sealed class Runtime : IDisposable
    {
        private Runtime(AppSettings settings, ILog log, SyncContext context, SyncEngine engine, IObjectStore store)
        {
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

        public static Runtime Create(string settingsPath, bool echoToConsole)
        {
            AppSettings settings = AppSettings.Load(settingsPath);
            var log = new FileLog(settings.ResolvePath(settings.Log.Folder), settings.Log.RetentionDays, echoToConsole);
            S3Credentials credentials = SecretStore.Load(settings.ResolvePath(settings.S3.SecretFile));
            var store = new S3ObjectStore(settings.S3, credentials);
            var context = new SyncContext(settings, log, new SyncRepository(settings.ConnectionString),
                new SqlTrackLookup(settings.ConnectionString), store, new NoOpWmsNotifier(), null);
            log.Info("START", "DwsImageSync " + typeof(Runtime).Assembly.GetName().Version + " using " + settingsPath);
            return new Runtime(settings, log, context, new SyncEngine(context), store);
        }

        public void Dispose()
        {
            Engine.Dispose();
            Store.Dispose();
        }
    }
}
