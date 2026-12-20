using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.MediaEncoding;
using System;
using System.Threading;

namespace EmbyImmich
{
    public sealed class RefreshLifetime : IServerEntryPoint
    {
        private RefreshJobs jobs;
        private RefreshJobs conversions;
        private readonly RefreshJobService refresh;
        private readonly ILogger logger;
        private Timer timer;
        private int ticking;
        public RefreshLifetime(IUserManager users, IAuthorizationContext authorization, ILibraryManager library,
            IFileSystem fileSystem, IServerConfigurationManager configuration, IServerApplicationHost serverHost,
            ILogManager logManager, IProviderManager providers, IImageProcessor images,
            IMediaSourceManager media, IItemRepository repository, IFfmpegManager ffmpeg)
        {
            refresh = new RefreshJobService(users, authorization, library, fileSystem, configuration, serverHost,
                providers, images, media, repository, ffmpeg);
            logger = logManager.GetLogger("Immich schedule");
        }
        public void Run()
        {
            jobs = Plugin.Instance.Jobs;
            conversions = Plugin.Instance.ConversionJobs;
            timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        }
        private async void Tick()
        {
            if (Interlocked.Exchange(ref ticking, 1) != 0) return;
            ImmichConfiguration config = null;
            try
            {
                config = Plugin.Instance.ReadSettings();
                if (!Plugin.Instance.Runtime.IsSchedulePaused(config))
                    ExportSchedule.RunDue(config, DateTimeOffset.UtcNow, ImmichService.ExportGate.CurrentCount == 0,
                        () => refresh.StartForOwner(new StartImmichRefresh { Operation = "Export" }, config.ExportScheduleOwner, true),
                        (next, message) => Plugin.Instance.UpdateSchedule(config, next, message));
                try { await refresh.TryStartConversionsAsync(false).ConfigureAwait(false); }
                catch (Exception error)
                {
                    logger.Error("Immich conversion could not start: {0}", OperationErrors.Describe(error, config.ApiKey));
                }
            }
            catch (Exception error)
            {
                var message = OperationErrors.Describe(error, config?.ApiKey);
                logger.Error("Immich schedule failed: {0}", message);
                if (config != null)
                {
                    try { Plugin.Instance.UpdateSchedule(config, config.ExportScheduleNextAt, "Scheduled Export could not start: " + message); }
                    catch (Exception persistenceError) { logger.Error("Immich schedule status could not be saved: {0}", OperationErrors.Describe(persistenceError, config.ApiKey)); }
                }
            }
            finally { Volatile.Write(ref ticking, 0); }
        }
        public void Dispose()
        {
            timer?.Dispose();
            jobs?.Dispose();
            conversions?.Dispose();
        }
    }
}
