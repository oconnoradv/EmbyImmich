using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Drawing;

namespace EmbyImmich
{
    public sealed class Plugin : BasePlugin<BasePluginConfiguration>, IHasWebPages, IHasThumbImage, IDisposable
    {
        private readonly SettingsStore settings;
        private readonly string pluginConfigurationsPath;
        internal RuntimeStateStore Runtime { get; }
        internal RefreshJobs Jobs { get; }
        internal RefreshJobs ConversionJobs { get; }
        internal RefreshCheckpoints Checkpoints { get; }
        internal SettingsLockStore SettingsLock { get; }
        internal PersonalAccountStore PersonalAccounts { get; }

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogManager logManager)
            : base(applicationPaths, xmlSerializer)
        {
            if (string.IsNullOrWhiteSpace(applicationPaths.PluginConfigurationsPath))
                throw new InvalidOperationException("The Emby plugin configuration directory is unavailable.");
            pluginConfigurationsPath = applicationPaths.PluginConfigurationsPath;
            settings = new SettingsStore(Path.Combine(applicationPaths.PluginConfigurationsPath, "EmbyImmich.private.json"));
            PersonalAccounts = new PersonalAccountStore(Path.Combine(applicationPaths.PluginConfigurationsPath, "EmbyImmich.personal.private.json"));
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
        internal void AcknowledgeImageRisk() => settings.AcknowledgeImageRisk();
        internal void UpdateAlbumNames(ImmichConfiguration expected, System.Collections.Generic.IReadOnlyCollection<ImmichAlbum> albums) =>
            settings.UpdateAlbumNames(expected, albums);
        internal void SaveSettings(ImmichConfiguration value)
        {
            var before = settings.Read();
            PersonalDirectories.ValidateSeparation(PersonalAccounts.Read().Policy.ExportBaseDirectory, value.OutputRoot);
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
        internal string ResetSettings(MediaBrowser.Controller.Library.ILibraryManager library)
        {
            var artworkMessage = "";
            Jobs.ResetHistory();
            ConversionJobs.ResetHistory();
            var retained = ResetPersistedSettings(settings, PersonalAccounts, Runtime, Checkpoints, SettingsLock, () =>
            {
                UpdateConfiguration(new BasePluginConfiguration());
                DeleteSettingsFile(ConfigurationFilePath);
                artworkMessage = LibraryArtwork.ResetDefaults(pluginConfigurationsPath, library);
            });
            return artworkMessage + PreparedDirectoryMessage(retained);
        }

        internal static int ResetPersistedSettings(SettingsStore settings, PersonalAccountStore personal,
            RuntimeStateStore runtime, RefreshCheckpoints checkpoints, SettingsLockStore settingsLock, Action resetEmbyConfiguration)
        {
            var retained = personal.Reset();
            settings.Reset();
            runtime.Reset();
            checkpoints.Clear();
            resetEmbyConfiguration();
            settingsLock.Reset();
            return retained;
        }

        internal void ResetLibraries()
        {
            Runtime.ResetLibraries(ReadSettings());
            Checkpoints.Reset();
            Jobs.ResetHistory();
            ConversionJobs.ResetHistory();
        }

        internal string ResetLibrarySettings(MediaBrowser.Controller.Library.ILibraryManager library)
        {
            settings.ResetLibraries();
            var retained = PersonalAccounts.ResetDirectorySelection();
            Runtime.ResetLibraries(ReadSettings());
            return LibraryArtwork.ResetDefaults(pluginConfigurationsPath, library) + PreparedDirectoryMessage(retained);
        }

        private static string PreparedDirectoryMessage(int retained) => retained == 0 ? "" :
            " Retained " + retained + " nonempty or unverified personal directories without changing their files.";

        internal static void DeleteSettingsFile(string path)
        {
            var directory = Path.GetDirectoryName(path);
            try { File.GetAttributes(directory); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            ExportPaths.EnsureNoLinks(directory);
            File.Delete(path);
            var prefix = Path.GetFileName(path) + ".";
            foreach (var temporary in Directory.EnumerateFiles(directory, prefix + "*.tmp"))
            {
                var name = Path.GetFileName(temporary);
                if (name.Length != prefix.Length + 32 + 4 ||
                    !Guid.TryParseExact(name.Substring(prefix.Length, 32), "N", out _)) continue;
                if ((File.GetAttributes(temporary) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new InvalidDataException("Reset refuses linked or directory-shaped temporary settings files.");
                File.Delete(temporary);
            }
        }

        public static Plugin Instance { get; private set; }
        public override Guid Id => new Guid("e8119f7d-e727-4af7-b5ec-2ad732125d76");
        public override string Name => "Immich";
        public override string Description => "Read-only Immich album export and direct photo/video catalog.";

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public Stream GetThumbImage() =>
            typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.ImmichLibrary.png")
            ?? throw new InvalidOperationException("The Immich plugin thumbnail is missing.");

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "embyimmichv24",
                    DisplayName = "Immich",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
                    IsMainConfigPage = true,
                    EnableInMainMenu = true,
                    EnableInUserMenu = false,
                    MenuSection = "advanced",
                    MenuIcon = ReadMenuIcon()
                },
                new PluginPageInfo
                {
                    Name = "embyimmichjsv24",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.js",
                    IsMainConfigPage = false,
                    EnableInMainMenu = false,
                    EnableInUserMenu = false
                }
            };
        }

        private static string ReadMenuIcon()
        {
            using (var stream = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.EmbyImmichFlower.svg")
                ?? throw new InvalidOperationException("The Immich menu icon is missing."))
            using (var reader = new StreamReader(stream))
                return reader.ReadToEnd().Replace("<svg ", "<svg width=\"1em\" height=\"1em\" aria-hidden=\"true\" focusable=\"false\" ");
        }
    }
}
