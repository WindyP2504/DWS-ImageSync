using System;
using System.ServiceProcess;

namespace DwsImageSync.Service
{
    internal sealed class ImageSyncService : ServiceBase
    {
        public const string Name = "DwsImageSync";
        private readonly Func<Runtime> createRuntime;
        private Runtime runtime;

        public ImageSyncService(Func<Runtime> createRuntime)
        {
            this.createRuntime = createRuntime;
            ServiceName = Name;
            CanStop = true;
            CanShutdown = true;
            CanPauseAndContinue = false;
            AutoLog = true;
        }

        protected override void OnStart(string[] args)
        {
            // Startup never blocks on SQL/S3: the engine keeps retrying in the background.
            runtime = createRuntime();
            runtime.Engine.Start();
        }

        protected override void OnStop()
        {
            RequestAdditionalTime(60000);
            StopRuntime();
        }

        protected override void OnShutdown()
        {
            StopRuntime();
        }

        private void StopRuntime()
        {
            if (runtime == null) return;
            runtime.Engine.Stop(TimeSpan.FromSeconds(45));
            runtime.Dispose();
            runtime = null;
        }
    }
}
