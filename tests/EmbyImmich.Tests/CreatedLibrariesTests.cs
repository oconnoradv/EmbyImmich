using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class CreatedLibrariesTests
    {
        [Fact]
        public async Task OptedInCleanupClearsOnlySelectionsAssociatedWithSuccessfullyCleanedLibraries()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                var removedDisabled = Guid.NewGuid();
                var retainedDisabled = Guid.NewGuid();
                var directory = Path.Combine(fixture.Albums, removedDisabled.ToString("D"));
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, DirectCatalog.AlbumMetadataName),
                    JsonSerializer.Serialize(new DirectAlbumMetadata { Id = removedDisabled }));
                var settings = new ImmichConfiguration { AlbumIds = Guid.NewGuid().ToString(), DirectAlbumIds = Guid.NewGuid().ToString(),
                    DisabledAlbumIds = removedDisabled + ", " + retainedDisabled, EnableNativeDirect = true, ExportRefreshInterval = "1" };
                var originalExport = settings.AlbumIds;
                var result = await fixture.Store.ResetAsync(fixture.Library, true, CancellationToken.None);
                SetupService.ClearCleanedSelections(settings, result);
                Assert.Equal(originalExport, settings.AlbumIds);
                Assert.Equal("", settings.DirectAlbumIds);
                Assert.Equal(retainedDisabled.ToString(), settings.DisabledAlbumIds);
                Assert.False(settings.EnableNativeDirect);
                Assert.Equal("1", settings.ExportRefreshInterval);
                Assert.False(File.Exists(Path.Combine(directory, DirectCatalog.AlbumMetadataName)));
            }
        }

        [Fact]
        public void ExportCleanupDisablesSchedulingWithoutDroppingDirectSelections()
        {
            var settings = new ImmichConfiguration { AlbumIds = Guid.NewGuid().ToString(), DirectAlbumIds = Guid.NewGuid().ToString(),
                EnableNativeDirect = true, ExportRefreshInterval = "1" };
            var direct = settings.DirectAlbumIds;
            var result = new LibraryResetResult();
            result.CleanedKinds.Add("Export");
            SetupService.ClearCleanedSelections(settings, result);
            Assert.Equal("", settings.AlbumIds);
            Assert.Equal(direct, settings.DirectAlbumIds);
            Assert.True(settings.EnableNativeDirect);
            Assert.Equal("Disabled", settings.ExportRefreshInterval);
        }

        [Fact]
        public async Task FailedOrInterruptedCleanupNeverClearsSavedSelections()
        {
            var settings = new ImmichConfiguration { AlbumIds = Guid.NewGuid().ToString(), ExportRefreshInterval = "1" };
            var original = settings.AlbumIds;
            var saved = false;
            var result = new LibraryResetResult();
            result.CleanedKinds.Add("Export");
            await Assert.ThrowsAsync<IOException>(() => SetupService.CompleteCleanupAsync(
                () => Task.FromException<LibraryResetResult>(new IOException("Partial removal")),
                outcome => { SetupService.ClearCleanedSelections(settings, outcome); saved = true; }));
            Assert.False(saved);
            Assert.Equal(original, settings.AlbumIds);
            await SetupService.CompleteCleanupAsync(() => Task.FromResult(result),
                outcome => { SetupService.ClearCleanedSelections(settings, outcome); saved = true; });
            Assert.True(saved);
            Assert.Equal("", settings.AlbumIds);
        }

        [Fact]
        public async Task ResetRemovesOnlyRecordedLibrariesAndKeepsContentsByDefault()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                fixture.Folders.Add(new VirtualFolderInfo { Name = "Immich direct", ItemId = "8", Locations = new[] { fixture.Albums } });
                var content = Path.Combine(fixture.Albums, "keep.jpg");
                File.WriteAllText(content, "keep");
                var restarted = new CreatedLibraries(fixture.ReceiptPath);
                var message = await restarted.ResetAsync(fixture.Library, false, CancellationToken.None);
                Assert.Equal("8", Assert.Single(fixture.Folders).ItemId);
                Assert.Equal("keep", File.ReadAllText(content));
                Assert.Contains("removed 1", message.Message);
                Assert.Single(restarted.Read());
            }
        }

        [Fact]
        public async Task ChangedLibraryPathBlocksResetWithoutRemovingOtherLibraries()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                fixture.Folders[0].Locations = new[] { fixture.Root };
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    fixture.Store.ResetAsync(fixture.Library, true, CancellationToken.None));
                Assert.Single(fixture.Folders);
                Assert.Equal(0, fixture.Removes);
            }
        }

        [Fact]
        public async Task DeletingDirectAlbumRemovesOnlyItsMetadataAndScansWithoutRemovingLibrary()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                var selected = Guid.NewGuid();
                var other = Guid.NewGuid();
                foreach (var id in new[] { selected, other })
                {
                    var path = Path.Combine(fixture.Albums, id.ToString("D"));
                    Directory.CreateDirectory(path);
                    File.WriteAllText(Path.Combine(path, DirectCatalog.AlbumMetadataName),
                        JsonSerializer.Serialize(new DirectAlbumMetadata { Id = id }));
                }
                var scans = 0;
                await fixture.Store.DeleteAlbumAsync(fixture.Library, selected, new ImmichConfiguration(), fixture.Albums,
                    (path, token) => { Assert.Equal(fixture.Albums, path); scans++; return Task.CompletedTask; }, CancellationToken.None);
                Assert.False(Directory.Exists(Path.Combine(fixture.Albums, selected.ToString("D"))));
                Assert.True(Directory.Exists(Path.Combine(fixture.Albums, other.ToString("D"))));
                Assert.Equal(1, scans);
                Assert.Equal(0, fixture.Removes);
                Assert.Single(fixture.Folders);
            }
        }

        [Fact]
        public async Task AlbumDeletionRejectsUnmanagedDirectFilesBeforeDeletingOrScanning()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                var selected = Guid.NewGuid();
                var path = Path.Combine(fixture.Albums, selected.ToString("D"));
                Directory.CreateDirectory(path);
                var metadata = Path.Combine(path, DirectCatalog.AlbumMetadataName);
                File.WriteAllText(metadata, JsonSerializer.Serialize(new DirectAlbumMetadata { Id = selected }));
                File.WriteAllText(Path.Combine(path, "keep.jpg"), "unmanaged");
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.DeleteAlbumAsync(fixture.Library,
                    selected, new ImmichConfiguration(), fixture.Albums, (_, __) => throw new Exception("Must not scan"), CancellationToken.None));
                Assert.True(File.Exists(metadata));
                Assert.Equal("unmanaged", File.ReadAllText(Path.Combine(path, "keep.jpg")));
            }
        }

        [Fact]
        public async Task DropContentsDeletesOnlyRecognizedDirectMetadataEvenAfterLibraryRemoval()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                var album = Guid.NewGuid();
                var asset = Guid.NewGuid();
                var directory = Path.Combine(fixture.Albums, album.ToString("D"));
                Directory.CreateDirectory(directory);
                var metadata = Path.Combine(directory, DirectCatalog.AlbumMetadataName);
                File.WriteAllText(metadata, JsonSerializer.Serialize(new DirectAlbumMetadata { Id = album }));
                var anchor = Path.Combine(directory, asset + DirectCatalog.AssetMetadataExtension);
                File.WriteAllText(anchor, JsonSerializer.Serialize(new DirectAssetMetadata { Id = asset, AlbumId = album }));
                var unrelated = Path.Combine(directory, "original.jpg");
                File.WriteAllText(unrelated, "keep");
                await fixture.Store.ResetAsync(fixture.Library, false, CancellationToken.None);
                Assert.True(File.Exists(metadata));
                Assert.True(File.Exists(anchor));
                await fixture.Store.ResetAsync(fixture.Library, true, CancellationToken.None);
                Assert.False(File.Exists(metadata));
                Assert.False(File.Exists(anchor));
                Assert.Equal("keep", File.ReadAllText(unrelated));
                Assert.Equal(1, fixture.Removes);
            }
        }

        [Fact]
        public async Task InvalidDirectMetadataFailsPreflightBeforeLibraryRemoval()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                var directory = Path.Combine(fixture.Albums, Guid.NewGuid().ToString("D"));
                Directory.CreateDirectory(directory);
                var metadata = Path.Combine(directory, DirectCatalog.AlbumMetadataName);
                File.WriteAllText(metadata, JsonSerializer.Serialize(new DirectAlbumMetadata { Id = Guid.NewGuid() }));
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    fixture.Store.ResetAsync(fixture.Library, true, CancellationToken.None));
                Assert.True(File.Exists(metadata));
                Assert.Single(fixture.Folders);
                Assert.Equal(0, fixture.Removes);
            }
        }

        [Fact]
        public async Task FailedEmbyRemovalDoesNotDropContentsOrReportSuccess()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                var manager = Stub<ILibraryManager>.Create((method, _) => method.Name == "GetVirtualFolders" ?
                    fixture.Folders : null);
                var settings = new ImmichConfiguration { DirectAlbumIds = Guid.NewGuid().ToString(), EnableNativeDirect = true };
                var selected = settings.DirectAlbumIds;
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    SetupService.CompleteCleanupAsync(() => fixture.Store.ResetAsync(manager, true, CancellationToken.None),
                        outcome => SetupService.ClearCleanedSelections(settings, outcome)));
                Assert.Single(fixture.Folders);
                Assert.Single(fixture.Store.Read());
                Assert.Equal(selected, settings.DirectAlbumIds);
                Assert.True(settings.EnableNativeDirect);
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task VerificationIsRequiredBeforeTheBackendCanRemoveAnything(bool confirm, bool confirmLibraries)
        {
            var manager = Stub<ILibraryManager>.Create((_, __) => throw new InvalidOperationException("Library must not be accessed"));
            var configuration = Stub<MediaBrowser.Controller.Configuration.IServerConfigurationManager>.Create((_, __) =>
                throw new InvalidOperationException("Configuration must not be accessed"));
            var service = new SetupService(manager, configuration)
            {
                Request = Stub<MediaBrowser.Model.Services.IRequest>.Create((_, __) => null)
            };
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.Post(new ResetImmichSettings { DropContents = true, Confirm = confirm, ConfirmLibraries = confirmLibraries }));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.Post(new ResetImmichLibraries { DropContents = true, Confirm = confirm, ConfirmLibraries = confirmLibraries }));
        }

        [Fact]
        public async Task UnavailableContentRootBlocksDroppingButNotLibraryOnlyReset()
        {
            using (var fixture = new Fixture())
            {
                fixture.Register("Direct", "7", fixture.Albums);
                Directory.Delete(fixture.Albums);
                await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
                    fixture.Store.ResetAsync(fixture.Library, true, CancellationToken.None));
                Assert.Equal(0, fixture.Removes);
                await fixture.Store.ResetAsync(fixture.Library, false, CancellationToken.None);
                Assert.Empty(fixture.Folders);
            }
        }

        [Theory]
        [InlineData("https://immich.example/api/", true)]
        [InlineData("https://different.example/api/", false)]
        public async Task LegacyExportRequiresExactLibraryPathAndMatchingOwnership(string server, bool valid)
        {
            using (var fixture = new Fixture())
            {
                fixture.Folders.Add(new VirtualFolderInfo { Name = "Immich exports", CollectionType = "",
                    ItemId = "7", Locations = new[] { fixture.Albums } });
                File.WriteAllText(Path.Combine(fixture.Root, ".embyimmich-manifest.json"),
                    JsonSerializer.Serialize(new ManagedExport.Manifest { Version = 2, Root = fixture.Root, Server = server }));
                var settings = new ImmichConfiguration { ServerUrl = "https://immich.example", OutputRoot = fixture.Root };
                if (valid)
                {
                    await fixture.Store.ResetAsync(fixture.Library, false, CancellationToken.None, settings);
                    Assert.Empty(fixture.Folders);
                    Assert.Equal("Export", Assert.Single(fixture.Store.Read()).Kind);
                    Assert.True(File.Exists(Path.Combine(fixture.Root, ".embyimmich-manifest.json")));
                }
                else
                {
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        fixture.Store.ResetAsync(fixture.Library, false, CancellationToken.None, settings));
                    Assert.Single(fixture.Folders);
                    Assert.Equal(0, fixture.Removes);
                }
            }
        }

        [Fact]
        public async Task LegacyNameOrSharedRootAloneNeverAuthorizesLibraryRemoval()
        {
            using (var fixture = new Fixture())
            {
                fixture.Folders.Add(new VirtualFolderInfo { Name = "Immich exports", CollectionType = "",
                    ItemId = "7", Locations = new[] { fixture.Root } });
                await fixture.Store.ResetAsync(fixture.Library, false, CancellationToken.None,
                    new ImmichConfiguration { ServerUrl = "https://immich.example", OutputRoot = fixture.Root });
                Assert.Single(fixture.Folders);
                Assert.Equal(0, fixture.Removes);
                Assert.Empty(fixture.Store.Read());
            }
        }

        private sealed class Fixture : IDisposable
        {
            internal string Root { get; } = Path.Combine(Path.GetTempPath(), "immich-reset-libraries-" + Guid.NewGuid().ToString("N"));
            internal string Albums => Path.Combine(Root, "albums");
            internal string ReceiptPath => Path.Combine(Root, "ownership.json");
            internal CreatedLibraries Store { get; }
            internal List<VirtualFolderInfo> Folders { get; } = new List<VirtualFolderInfo>();
            internal ILibraryManager Library { get; }
            internal int Removes { get; private set; }
            internal Fixture()
            {
                Directory.CreateDirectory(Albums);
                Store = new CreatedLibraries(ReceiptPath);
                Library = Stub<ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name == "GetVirtualFolders") return Folders;
                    if (method.Name == "RemoveVirtualFolder")
                    {
                        Assert.False((bool)arguments[1]);
                        Removes++;
                        Folders.RemoveAll(folder => folder.ItemId == arguments[0].ToString());
                        return null;
                    }
                    throw new InvalidOperationException(method.Name);
                });
            }
            internal void Register(string kind, string id, string path)
            {
                var folder = new VirtualFolderInfo { Name = "Created by plugin", ItemId = id, Locations = new[] { path } };
                Folders.Add(folder);
                Store.Record(kind, folder, path);
            }
            public void Dispose() => Directory.Delete(Root, true);
        }
    }
}
