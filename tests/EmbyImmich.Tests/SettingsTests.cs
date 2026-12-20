using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MediaBrowser.Controller.Net;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class SettingsTests
    {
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
                store.Save(new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret",
                    AlbumIds = id.ToString(), DisabledAlbumIds = disabled.ToString() });
                Assert.Empty(store.Read().AlbumNames);
                var expected = store.Read();
                store.UpdateAlbumNames(expected, new[] { new ImmichAlbum(id, "Holiday", 1, null),
                    new ImmichAlbum(disabled, "Disabled album", 1, null), new ImmichAlbum(newlySelected, "New album", 1, null) });
                var restarted = new SettingsStore(path);
                Assert.Equal("Holiday", ImmichService.ToResponse(restarted.Read()).AlbumNames.Single(name => name.Id == id).Name);
                restarted.Save(new ImmichConfiguration { ServerUrl = expected.ServerUrl, AlbumIds = newlySelected.ToString(),
                    DisabledAlbumIds = disabled.ToString() });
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
                store.Save(new ImmichConfiguration { ServerUrl = "https://immich.example", OutputRoot = "new root",
                    DirectAlbumIds = "a1111111-1111-4111-8111-111111111111" });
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
                typeof(CheckImmichPermissions), typeof(GetImmichSettings), typeof(SaveImmichSettings), typeof(ApplyImmichLibraryNames),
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
                store.Save(new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret",
                    AlbumIds = "a1111111-1111-4111-8111-111111111111", ShowSetupTools = true });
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
                store.Save(new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret",
                    DirectLibraryName = null, ExportLibraryName = null });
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
        }

        [Fact]
        public void PluginAndAdvancedMenuDisplayImmich()
        {
            var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
            Assert.Equal("Immich", plugin.Name);
            Assert.Equal("Immich", plugin.GetPages().Single(page => page.IsMainConfigPage).DisplayName);
            Assert.Equal(new Guid("e8119f7d-e727-4af7-b5ec-2ad732125d76"), plugin.Id);
        }
    }
}
