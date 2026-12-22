using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Xml.Linq;
using MediaBrowser.Controller.Net;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class SettingsTests
    {
        [Fact]
        public void ImageRiskRequiresExplicitCurrentAcknowledgementAndSurvivesOrdinarySaves()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-image-risk-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SettingsStore(Path.Combine(directory, "settings.json"));
                Assert.Throws<InvalidOperationException>(() => ImageRisk.RequireAcknowledgement(store.Read()));
                store.Save(new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret",
                    ImageRiskAcknowledgementVersion = ImageRisk.CurrentVersion });
                Assert.False(ImmichService.ToResponse(store.Read()).ImageRiskAcknowledged);
                store.AcknowledgeImageRisk();
                Assert.True(ImmichService.ToResponse(new SettingsStore(Path.Combine(directory, "settings.json")).Read()).ImageRiskAcknowledged);
                store.Save(new ImmichConfiguration { ServerUrl = "https://immich.example" });
                ImageRisk.RequireAcknowledgement(store.Read());
                Assert.Throws<InvalidOperationException>(() => ImageRisk.RequireAcknowledgement(
                    new ImmichConfiguration { ImageRiskAcknowledgementVersion = ImageRisk.CurrentVersion + 1 }));
                store.Reset();
                Assert.Throws<InvalidOperationException>(() => ImageRisk.RequireAcknowledgement(store.Read()));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void NewAlbumSelectionsRequireAcknowledgementButExistingSelectionsCanBeRetainedOrRemoved()
        {
            var first = Guid.NewGuid().ToString();
            var second = Guid.NewGuid().ToString();
            var existing = new ImmichConfiguration { AlbumIds = first, DirectAlbumIds = "" };
            ImmichService.RequireAlbumSelectionAcknowledgement(existing,
                new SaveImmichSettings { AlbumIds = first.ToUpperInvariant() });
            ImmichService.RequireAlbumSelectionAcknowledgement(existing, new SaveImmichSettings());
            ImmichService.RequireAlbumSelectionAcknowledgement(existing, new SaveImmichSettings { DisabledAlbumIds = first });
            Assert.Throws<InvalidOperationException>(() => ImmichService.RequireAlbumSelectionAcknowledgement(existing,
                new SaveImmichSettings { AlbumIds = first + "," + second }));
            Assert.Throws<InvalidOperationException>(() => ImmichService.RequireAlbumSelectionAcknowledgement(existing,
                new SaveImmichSettings { AlbumIds = first, DirectAlbumIds = first }));
            Assert.Throws<InvalidOperationException>(() => ImmichService.RequireAlbumSelectionAcknowledgement(existing,
                new SaveImmichSettings { AlbumIds = first, DisabledAlbumIds = second }));
            existing.ImageRiskAcknowledgementVersion = ImageRisk.CurrentVersion;
            ImmichService.RequireAlbumSelectionAcknowledgement(existing,
                new SaveImmichSettings { AlbumIds = second, DirectAlbumIds = first });
        }

        [Fact]
        public void AlbumNamesSurviveReopeningAndOrdinarySavesButNotCredentialChanges()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-album-names-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "settings.json");
                var store = new SettingsStore(path);
                var id = Guid.NewGuid(); var disabled = Guid.NewGuid(); var newlySelected = Guid.NewGuid();
                store.Save(new ImmichConfiguration
                {
                    ServerUrl = "https://immich.example",
                    ApiKey = "secret",
                    AlbumIds = id.ToString(),
                    DisabledAlbumIds = disabled.ToString()
                });
                Assert.Empty(store.Read().AlbumNames);
                var expected = store.Read();
                store.UpdateAlbumNames(expected, new[] { new ImmichAlbum(id, "Holiday", 1, null),
                    new ImmichAlbum(disabled, "Disabled album", 1, null), new ImmichAlbum(newlySelected, "New album", 1, null) });
                var restarted = new SettingsStore(path);
                Assert.Equal("Holiday", ImmichService.ToResponse(restarted.Read()).AlbumNames.Single(name => name.Id == id).Name);
                restarted.Save(new ImmichConfiguration
                {
                    ServerUrl = expected.ServerUrl,
                    AlbumIds = newlySelected.ToString(),
                    DisabledAlbumIds = disabled.ToString()
                });
                Assert.Contains(restarted.Read().AlbumNames, name => name.Id == newlySelected && name.Name == "New album");
                restarted.UpdateAlbumNames(expected, new[] { new ImmichAlbum(id, "Renamed", 1, null) });
                Assert.Contains(restarted.Read().AlbumNames, name => name.Id == disabled && name.Name == "Disabled album");
                Assert.Contains(restarted.Read().AlbumNames, name => name.Id == newlySelected && name.Name == "New album");
                Assert.Contains(restarted.Read().AlbumNames, name => name.Id == id && name.Name == "Renamed");
                restarted.Save(new ImmichConfiguration { ServerUrl = expected.ServerUrl, ApiKey = "changed-key" });
                Assert.Empty(restarted.Read().AlbumNames);
                restarted.UpdateAlbumNames(expected, new[] { new ImmichAlbum(id, "Stale response", 1, null) });
                Assert.Empty(restarted.Read().AlbumNames);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void DisabledAlbumsSurviveSettingsRoundTripAndCannotAlsoBeEnabled()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-disabled-albums-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "settings.json");
                var id = Guid.NewGuid().ToString("D");
                var store = new SettingsStore(path);
                store.Save(new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret", DisabledAlbumIds = id });
                Assert.Equal(id, new SettingsStore(path).Read().DisabledAlbumIds);
                Assert.Equal(id, ImmichService.ToResponse(store.Read()).DisabledAlbumIds);
                var before = File.ReadAllBytes(path);
                var config = store.Read();
                config.DirectAlbumIds = id;
                Assert.Throws<ArgumentException>(() => store.Save(config));
                Assert.Equal(before, File.ReadAllBytes(path));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void SavingWithoutAKeyKeepsItOnlyForTheSameServer()
        {
            var directory = Path.Combine(Path.GetTempPath(), "embyimmich-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SettingsStore(Path.Combine(directory, "settings.json"));
                store.Save(new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret" });
                store.Save(new ImmichConfiguration
                {
                    ServerUrl = "https://immich.example",
                    OutputRoot = "new root",
                    DirectAlbumIds = "a1111111-1111-4111-8111-111111111111"
                });
                Assert.Equal("secret", store.Read().ApiKey);
                Assert.Equal("a1111111-1111-4111-8111-111111111111", store.Read().DirectAlbumIds);
                Assert.Throws<ArgumentException>(() =>
                    store.Save(new ImmichConfiguration { ServerUrl = "https://other.example" }));
                Assert.Equal("https://immich.example", store.Read().ServerUrl);
                Assert.Equal("secret", store.Read().ApiKey);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void SettingsAndExportEndpointsRequireAdminAndDoNotExposeSecret()
        {
            foreach (var type in new[] { typeof(GetImmichAlbums), typeof(ExportImmichAlbums),
                typeof(PreviewManagedExport), typeof(ApplyManagedExport),
                typeof(CreateImmichLibrary),
                typeof(CheckImmichPermissions), typeof(GetImmichSettings), typeof(SaveImmichSettings), typeof(AcknowledgeImmichImageRisk), typeof(ApplyImmichLibraryNames),
                typeof(TestImmichConnection), typeof(GetImmichRefreshStatus), typeof(StartImmichRefresh), typeof(CancelImmichRefresh) })
            {
                var attribute = type.GetCustomAttribute<AuthenticatedAttribute>();
                Assert.NotNull(attribute);
                Assert.Equal("Admin", attribute.Roles);
            }
            Assert.DoesNotContain(typeof(ImmichSettingsResponse).GetProperties(), property =>
                property.Name.Equals("ApiKey", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(typeof(Plugin).BaseType.GenericTypeArguments.Single().GetProperties(), property =>
                property.Name.Equals("ApiKey", StringComparison.OrdinalIgnoreCase));
            Assert.False(new ApplyManagedExport().RemoveMissing);
        }

        [Fact]
        public void FactoryResetClearsPrivateSettingsWithoutDeletingExportsOrManifest()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new SettingsStore(Path.Combine(directory, "settings.json"));
                var image = Path.Combine(directory, "existing.jpg");
                var manifest = Path.Combine(directory, ".embyimmich-manifest.json");
                File.WriteAllText(image, "keep-image");
                File.WriteAllText(manifest, "keep-manifest");
                store.Save(new ImmichConfiguration
                {
                    ServerUrl = "https://immich.example",
                    ApiKey = "secret",
                    AlbumIds = "a1111111-1111-4111-8111-111111111111",
                    ShowSetupTools = true
                });
                store.Reset();
                Assert.Null(store.Read().ApiKey);
                Assert.Null(store.Read().ServerUrl);
                Assert.Null(store.Read().AlbumIds);
                Assert.False(store.Read().ShowSetupTools);
                Assert.Equal("keep-image", File.ReadAllText(image));
                Assert.Equal("keep-manifest", File.ReadAllText(manifest));
                foreach (var type in new[] { typeof(GetImmichSetup), typeof(ResetImmichSettings), typeof(ResetImmichLibraries), typeof(DeleteImmichAlbum) })
                    Assert.Equal("Admin", type.GetCustomAttribute<AuthenticatedAttribute>().Roles);
                Assert.False(new ResetImmichSettings().Confirm);
                Assert.False(new ResetImmichSettings().DropContents);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void FactoryResetRemovesPersistedSettingsAndRetainsOwnershipAndMedia()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-factory-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var settingsPath = Path.Combine(directory, "settings.json");
                var personalPath = Path.Combine(directory, "personal.json");
                var runtimePath = Path.Combine(directory, "runtime.json");
                var checkpointsPath = Path.Combine(directory, "checkpoints.json");
                var lockPath = Path.Combine(directory, "lock.json");
                var xmlPath = Path.Combine(directory, "plugin.xml");
                var manifest = Path.Combine(directory, ".embyimmich-manifest.json");
                var ownership = Path.Combine(directory, "libraries.json");
                var media = Path.Combine(directory, "photo.jpg");
                var settings = new SettingsStore(settingsPath);
                var config = new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "admin-key" };
                settings.Save(config);
                var personal = new PersonalAccountStore(personalPath);
                personal.SaveAccount(Guid.NewGuid(), new PersonalAccount { ServerUrl = config.ServerUrl, ApiKey = "personal-key" });
                var runtime = new RuntimeStateStore(runtimePath);
                runtime.RecordConnection(settings.Read());
                var checkpoints = new RefreshCheckpoints(checkpointsPath);
                checkpoints.Begin(settings.Read(), "Export", 1);
                using (var gate = new SemaphoreSlim(1, 1))
                {
                    var settingsLock = new SettingsLockStore(lockPath, gate);
                    settingsLock.Set(true);
                    File.WriteAllText(xmlPath, "old settings");
                    foreach (var retained in new[] { manifest, ownership, media }) File.WriteAllText(retained, "retain");
                    Plugin.ResetPersistedSettings(settings, personal, runtime, checkpoints, settingsLock, () => File.Delete(xmlPath));
                    foreach (var removed in new[] { settingsPath, personalPath, runtimePath, checkpointsPath, lockPath, xmlPath })
                        Assert.False(File.Exists(removed), removed);
                    foreach (var retained in new[] { manifest, ownership, media }) Assert.Equal("retain", File.ReadAllText(retained));
                    Assert.Null(new SettingsStore(settingsPath).Read().ApiKey);
                    Assert.Empty(new PersonalAccountStore(personalPath).Read().Accounts);
                    Assert.False(new RuntimeStateStore(runtimePath).ReadSetup(new SettingsStore(settingsPath).Read(), false, false).ConnectionVerified);
                    Assert.False(new SettingsLockStore(lockPath, gate).Read());
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void FactoryResetFailureIsVisibleAndKeepsSettingsLocked()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-failed-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                using (var gate = new SemaphoreSlim(1, 1))
                {
                    var settingsLock = new SettingsLockStore(Path.Combine(directory, "lock.json"), gate);
                    settingsLock.Set(true);
                    var error = Assert.Throws<IOException>(() => Plugin.ResetPersistedSettings(
                        new SettingsStore(Path.Combine(directory, "settings.json")),
                        new PersonalAccountStore(Path.Combine(directory, "personal.json")),
                        new RuntimeStateStore(Path.Combine(directory, "runtime.json")),
                        new RefreshCheckpoints(Path.Combine(directory, "checkpoints.json")),
                        settingsLock, () => throw new IOException("injected failure")));
                    Assert.Equal("injected failure", error.Message);
                    Assert.True(settingsLock.Read());
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void LibraryResetPersistsClearedDeliveryStateWithoutRequiringAConnection()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-library-settings-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "settings.json");
                File.WriteAllText(path, "{\"OutputRoot\":\"old\",\"AlbumIds\":\"old\",\"DisabledAlbumIds\":\"old\"," +
                    "\"ServerUrl\":\"https://immich.example\",\"ApiKey\":\"key\",\"EnableNativeDirect\":true," +
                    "\"AlbumNames\":[{\"Id\":\"11111111-1111-4111-8111-111111111111\",\"Name\":\"old\"}]}");
                var store = new SettingsStore(path);
                store.ResetLibraries();
                var restarted = new SettingsStore(path).Read();
                Assert.Null(restarted.OutputRoot);
                Assert.Equal("", restarted.AlbumIds);
                Assert.Equal("", restarted.DisabledAlbumIds);
                Assert.Empty(restarted.AlbumNames);
                Assert.False(restarted.EnableNativeDirect);
                Assert.Equal("key", restarted.ApiKey);
                Assert.Equal("https://immich.example", restarted.ServerUrl);
                store.Reset();
                store.ResetLibraries();
                Assert.Null(store.Read().ApiKey);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void UnreadableSettingsCannotBeReplacedWithDefaultsByLibraryReset()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-reset-unreadable-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "settings.json");
            Directory.CreateDirectory(path);
            try
            {
                var store = new SettingsStore(path);
                Assert.Throws<UnauthorizedAccessException>(() => store.Read());
                Assert.Throws<UnauthorizedAccessException>(() => store.ResetLibraries());
                Assert.True(Directory.Exists(path));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void FactoryResetRemovesAbandonedSecretWritesButNotUnrelatedFiles()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-reset-temporary-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "EmbyImmich.private.json");
                var abandoned = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var unrelated = path + ".notes.tmp";
                var otherPlugin = Path.Combine(directory, "OtherPlugin.json." + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(abandoned, "abandoned secret");
                File.WriteAllText(unrelated, "unmanaged");
                File.WriteAllText(otherPlugin, "other plugin");
                new SettingsStore(path).Reset();
                Assert.False(File.Exists(abandoned));
                Assert.Equal("unmanaged", File.ReadAllText(unrelated));
                Assert.Equal("other plugin", File.ReadAllText(otherPlugin));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void LegacySettingsDefaultToBothMediaTypesAndNewSelectionsPersist()
        {
            var directory = Path.Combine(Path.GetTempPath(), "embyimmich-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "settings.json");
                File.WriteAllText(path, "{\"ServerUrl\":\"https://immich.example\",\"ApiKey\":\"secret\"}");
                var store = new SettingsStore(path);
                var legacy = store.Read();
                Assert.True(legacy.ExportPhotos);
                Assert.True(legacy.ExportVideos);
                Assert.True(legacy.NormalizeExportVideos);
                Assert.False(legacy.DisableAdminPreview);
                Assert.False(legacy.EnableNativeDirect);
                legacy.ExportPhotos = false;
                legacy.DisableAdminPreview = true;
                legacy.EnableNativeDirect = true;
                legacy.EmbyPublicUrl = "http://127.0.0.1:8096/emby";
                store.Save(legacy);
                Assert.False(store.Read().ExportPhotos);
                Assert.True(store.Read().ExportVideos);
                Assert.True(store.Read().DisableAdminPreview);
                Assert.True(store.Read().EnableNativeDirect);
                Assert.Equal(legacy.EmbyPublicUrl, store.Read().EmbyPublicUrl);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void LibraryNamesHaveBackwardCompatibleDefaultsAndPersistValidatedValues()
        {
            var directory = Path.Combine(Path.GetTempPath(), "embyimmich-library-names-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "settings.json");
                File.WriteAllText(path, "{\"ServerUrl\":\"https://immich.example\",\"ApiKey\":\"secret\"}");
                var store = new SettingsStore(path);
                var legacy = store.Read();
                Assert.Equal(ImmichLibraryNames.DefaultDirect, legacy.DirectLibraryName);
                Assert.Equal(ImmichLibraryNames.DefaultExport, legacy.ExportLibraryName);
                legacy.DirectLibraryName = "  Photos from Immich  ";
                legacy.ExportLibraryName = "Archive";
                store.Save(legacy);
                store.Save(new ImmichConfiguration
                {
                    ServerUrl = "https://immich.example",
                    ApiKey = "secret",
                    DirectLibraryName = null,
                    ExportLibraryName = null
                });
                var reopened = new SettingsStore(path).Read();
                Assert.Equal("Photos from Immich", reopened.DirectLibraryName);
                Assert.Equal("Archive", reopened.ExportLibraryName);
                Assert.Equal("Photos from Immich", ImmichService.ToResponse(reopened).DirectLibraryName);
                Assert.Equal("Archive", ImmichService.ToResponse(reopened).ExportLibraryName);

                var previous = File.ReadAllBytes(path);
                reopened.DirectLibraryName = "  ";
                Assert.Throws<ArgumentException>(() => store.Save(reopened));
                Assert.Equal(previous, File.ReadAllBytes(path));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void PluginContainsAdminPageResources()
        {
            var names = typeof(Plugin).Assembly.GetManifestResourceNames();
            Assert.Contains("EmbyImmich.Configuration.configPage.html", names);
            Assert.Contains("EmbyImmich.Configuration.configPage.js", names);
            Assert.Contains("EmbyImmich.Resources.DirectLibrary.png", names);
            Assert.Contains("EmbyImmich.Resources.DirectLibrary-artwork.txt", names);
            var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
            var pages = plugin.GetPages().ToArray();
            Assert.Contains(pages, page => page.IsMainConfigPage && page.Name == "embyimmichv24");
            Assert.Contains(pages, page => page.Name == "embyimmichjsv24");
            using (var stream = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Configuration.configPage.html"))
            using (var reader = new StreamReader(stream))
            {
                var html = reader.ReadToEnd();
                Assert.Contains("data-controller=\"__plugin/embyimmichjsv24\"", html);
                Assert.Contains("aria-label=\"Setup Checklist\"><h3>Setup Checklist</h3>", html);
            }
        }

        [Fact]
        public void PluginAndAdvancedMenuDisplayImmich()
        {
            var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
            var mainPage = plugin.GetPages().Single(page => page.IsMainConfigPage);
            Assert.Equal("Immich", plugin.Name);
            Assert.Equal("Immich", mainPage.DisplayName);
            Assert.True(mainPage.EnableInMainMenu);
            Assert.Equal(new MediaBrowser.Model.Plugins.PluginPageInfo().MenuSection, mainPage.MenuSection);
            Assert.NotEqual("advanced", mainPage.MenuSection);
            Assert.DoesNotContain(plugin.GetPages(), page => page.EnableInUserMenu || page.Name.StartsWith("myimmichphotos", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(new Guid("e8119f7d-e727-4af7-b5ec-2ad732125d76"), plugin.Id);
        }

        [Fact]
        public void AdvancedMenuUsesTheEmbeddedPetalArtworkAsADecorativeIcon()
        {
            var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
            var icon = XDocument.Parse(plugin.GetPages().Single(page => page.IsMainConfigPage).MenuIcon);
            XNamespace svg = "http://www.w3.org/2000/svg";
            Assert.Equal("svg", icon.Root.Name.LocalName);
            Assert.Equal("true", (string)icon.Root.Attribute("aria-hidden"));
            Assert.Equal("1em", (string)icon.Root.Attribute("width"));
            Assert.Equal("1em", (string)icon.Root.Attribute("height"));
            using (var stream = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.EmbyImmichFlower.svg"))
            {
                var original = XDocument.Load(stream);
                Assert.True(XNode.DeepEquals(original.Root.Element(svg + "g"), icon.Root.Element(svg + "g")));
            }
            Assert.All(icon.Descendants(), element =>
                Assert.Contains(element.Name.LocalName, new[] { "svg", "title", "g", "ellipse" }));
            Assert.DoesNotContain(icon.Descendants().Attributes(), attribute =>
                attribute.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                attribute.Name.LocalName == "href");
        }

        [Fact]
        public void PluginListThumbnailReturnsTheEmbeddedImmichPngAsAnIndependentStream()
        {
            var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
            var thumbnail = Assert.IsAssignableFrom<MediaBrowser.Common.Plugins.IHasThumbImage>(plugin);
            Assert.Equal(MediaBrowser.Model.Drawing.ImageFormat.Png, thumbnail.ThumbImageFormat);
            using (var first = thumbnail.GetThumbImage())
            using (var second = thumbnail.GetThumbImage())
            using (var original = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.ImmichLibrary.png"))
            using (var actual = new MemoryStream())
            using (var expected = new MemoryStream())
            {
                first.CopyTo(actual);
                original.CopyTo(expected);
                Assert.Equal(expected.ToArray(), actual.ToArray());
                Assert.Equal(0, second.Position);
                Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, actual.ToArray().Take(8));
            }
        }
    }
}
