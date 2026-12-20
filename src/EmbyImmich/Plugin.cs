using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Logging;

namespace EmbyImmich
{
    public sealed class Plugin : BasePlugin<BasePluginConfiguration>, IHasWebPages, IDisposable
    {
        private readonly SettingsStore settings;
        internal RuntimeStateStore Runtime { get; }
        internal RefreshJobs Jobs { get; }
        internal RefreshJobs ConversionJobs { get; }
        internal RefreshCheckpoints Checkpoints { get; }
        internal SettingsLockStore SettingsLock { get; }

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogManager logManager)
            : base(applicationPaths, xmlSerializer)
        {
            if (string.IsNullOrWhiteSpace(applicationPaths.PluginConfigurationsPath))
                throw new InvalidOperationException("The Emby plugin configuration directory is unavailable.");
            settings = new SettingsStore(Path.Combine(applicationPaths.PluginConfigurationsPath, "EmbyImmich.private.json"));
            SettingsLock = new SettingsLockStore(Path.Combine(applicationPaths.PluginConfigurationsPath, "EmbyImmich.lock.json"),
                ImmichService.ExportGate);
            Runtime = new RuntimeStateStore(Path.Combine(applicationPaths.PluginConfigurationsPath, "EmbyImmich.runtime.json"));
            Checkpoints = new RefreshCheckpoints(Path.Combine(applicationPaths.PluginConfigurationsPath, "EmbyImmich.checkpoints.json"));
            var logger = logManager.GetLogger("Immich refresh");
            Jobs = new RefreshJobs(ImmichService.ExportGate, message => logger.Error("Immich refresh failed: {0}", message),
                status =>
                {
                    Runtime.RecordRefresh(ReadSettings(), status);
                    if (status.State == "Completed" && status.Conflicts == 0) Checkpoints.Finish(status.Operation);
                }, Runtime.ReadRefresh(ReadSettings()));
            ConversionJobs = new RefreshJobs(ImmichService.ExportGate, message => logger.Error("Immich conversion failed: {0}", message),
                status => Runtime.RecordConversion(ReadSettings(), status), Runtime.ReadRefresh(ReadSettings()).ConversionStatus);
            Instance = this;
        }
        public void Dispose()
        {
            Jobs.Dispose();
            ConversionJobs.Dispose();
        }

        internal ImmichConfiguration ReadSettings() => settings.Read();
        internal void UpdateAlbumNames(ImmichConfiguration expected, System.Collections.Generic.IReadOnlyCollection<ImmichAlbum> albums) =>
            settings.UpdateAlbumNames(expected, albums);
        internal void SaveSettings(ImmichConfiguration value)
        {
            var before = settings.Read();
            settings.Save(value);
            if (!RuntimeStateStore.SameBinding(before, settings.Read()))
            {
                var current = Runtime.ReadRefresh(settings.Read());
                Jobs.ResetHistory(current);
                ConversionJobs.ResetHistory(current.ConversionStatus);
            }
        }
        internal void UpdateSchedule(ImmichConfiguration expected, DateTimeOffset? next, string message)
        {
            if (!Runtime.IsSchedulePaused(expected)) settings.UpdateSchedule(expected, next, message);
        }
        internal void ResetSettings()
        {
            settings.Reset();
            Runtime.Reset();
            Checkpoints.Reset();
            Jobs.ResetHistory();
            ConversionJobs.ResetHistory();
        }

        internal void ResetLibraries()
        {
            Runtime.ResetLibraries(ReadSettings());
            Checkpoints.Reset();
            Jobs.ResetHistory();
            ConversionJobs.ResetHistory();
        }

        public static Plugin Instance { get; private set; }
        public override Guid Id => new Guid("e8119f7d-e727-4af7-b5ec-2ad732125d76");
        public override string Name => "Immich";
        public override string Description => "Read-only Immich album export and direct photo/video catalog.";

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "embyimmichv16",
                    DisplayName = "Immich",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
                    IsMainConfigPage = true,
                    EnableInMainMenu = true,
                    EnableInUserMenu = false,
                    MenuSection = "advanced",
                    MenuIcon = "local_florist"
                },
                new PluginPageInfo
                {
                    Name = "embyimmichjsv16",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.js",
                    IsMainConfigPage = false,
                    EnableInMainMenu = false,
                    EnableInUserMenu = false
                }
            };
        }
    }
}
