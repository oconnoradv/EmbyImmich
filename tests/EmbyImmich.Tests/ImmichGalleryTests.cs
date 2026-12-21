using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class ImmichGalleryTests
    {
        [Fact]
        public async Task CreatesOneGalleryAndAddsExportWithoutReplacingItsIdentity()
        {
            using var fixture = new Fixture();
            var first = fixture.Gallery.Ensure();
            Assert.Equal(ImmichGallery.Name, first.Name);
            Assert.Contains(fixture.Direct, first.Locations);
            Assert.Contains(ImmichGallery.PlaceholderPath(fixture.Direct), first.Locations);
            Assert.Single(fixture.Receipts.Read());
            Directory.CreateDirectory(fixture.Export);
            var updated = fixture.Gallery.Ensure();
            Assert.Equal(first.ItemId, updated.ItemId);
            Assert.Equal(new[] { fixture.Direct, fixture.Export }, updated.Locations);
            Assert.Equal(2, fixture.Receipts.Read().Count);
            Assert.Equal("7", fixture.Gallery.Ensure().ItemId);
            await fixture.Receipts.ResetAsync(fixture.Library, false, CancellationToken.None);
            Assert.Empty(fixture.Folders);
            Assert.Equal(1, fixture.Removes);
        }

        [Fact]
        public void DirectCreatesGalleryWhenConfiguredExportStorageIsMissing()
        {
            using var fixture = new Fixture();
            Directory.Delete(fixture.Output);
            var gallery = new ImmichGallery(fixture.Library, fixture.Receipts, fixture.Direct, fixture.Output).Ensure();
            Assert.Equal(new[] { fixture.Direct, ImmichGallery.PlaceholderPath(fixture.Direct) }, gallery.Locations);
            Assert.False(Directory.Exists(fixture.Output));
            Assert.Single(fixture.Receipts.Read());
            DirectCatalog.RequirePublishedLibrary(fixture.Library, null, fixture.Direct, fixture.Output);
            Assert.Throws<DirectoryNotFoundException>(() => ExportPaths.ValidateRoot(fixture.Output, false));
        }

        [Fact]
        public void DirectKeepsExistingGalleryLocationsWhenExportStorageBecomesUnavailable()
        {
            using var fixture = new Fixture();
            Directory.CreateDirectory(fixture.Export);
            var first = fixture.Gallery.Ensure();
            Directory.Delete(fixture.Export);
            Directory.Delete(fixture.Output);
            var updated = new ImmichGallery(fixture.Library, fixture.Receipts, fixture.Direct, fixture.Output).Ensure();
            Assert.Equal(first.ItemId, updated.ItemId);
            Assert.Equal(new[] { fixture.Direct, fixture.Export }, updated.Locations);
            Assert.False(Directory.Exists(fixture.Output));
            DirectCatalog.RequirePublishedLibrary(fixture.Library, null, fixture.Direct, fixture.Output);
        }

        [Fact]
        public void RefusesLegacyAndUnrelatedLibrariesWithoutChangingThem()
        {
            using var fixture = new Fixture();
            fixture.Folders.Add(new VirtualFolderInfo
            {
                ItemId = "8", Name = "Existing", Locations = new[] { fixture.Direct }
            });
            Assert.Throws<InvalidOperationException>(() => fixture.Gallery.Ensure());
            Assert.Single(fixture.Folders);
            Assert.Empty(fixture.Receipts.Read());
            Assert.False(Directory.Exists(fixture.Direct));
        }

        [Fact]
        public void ExportFirstCreatesDirectAndExportUnderTheSameGallery()
        {
            using var fixture = new Fixture();
            Directory.CreateDirectory(fixture.Export);
            var gallery = fixture.Gallery.Ensure();
            Assert.Equal(new[] { fixture.Direct, fixture.Export }, gallery.Locations);
            Assert.True(Directory.Exists(fixture.Direct));
            Assert.Equal(new[] { "Direct", "Export" }, fixture.Receipts.Read().Select(entry => entry.Kind).ToArray());
        }

        [Fact]
        public void ReplacesReceiptsForManuallyRemovedLegacyLibraries()
        {
            using var fixture = new Fixture();
            Directory.CreateDirectory(fixture.Export);
            fixture.Receipts.Record("Direct", new VirtualFolderInfo { ItemId = "10" }, fixture.Direct);
            fixture.Receipts.Record("Export", new VirtualFolderInfo { ItemId = "11" }, fixture.Export);
            fixture.Gallery.Ensure();
            Assert.All(fixture.Receipts.Read(), entry => Assert.Equal("7", entry.ItemId));
        }

        [Fact]
        public void RefusesChangedGalleryLocationsBeforeModifyingIt()
        {
            using var fixture = new Fixture();
            var gallery = fixture.Gallery.Ensure();
            gallery.Locations = new[] { fixture.Direct, Path.Combine(fixture.Root, "unrelated") };
            Assert.Throws<InvalidOperationException>(() => fixture.Gallery.Ensure());
            Assert.Single(fixture.Folders);
        }

        [Fact]
        public void DirectHandoffAcceptsOnlyTheExpectedGalleryLocations()
        {
            using var fixture = new Fixture();
            Directory.CreateDirectory(fixture.Export);
            var gallery = fixture.Gallery.Ensure();
            DirectCatalog.RequirePublishedLibrary(fixture.Library, null, fixture.Direct, fixture.Output);
            gallery.Locations = new[] { fixture.Direct, Path.Combine(fixture.Root, "unrelated") };
            Assert.Throws<InvalidOperationException>(() =>
                DirectCatalog.RequirePublishedLibrary(fixture.Library, null, fixture.Direct, fixture.Output));
        }

        [Fact]
        public void BranchLabelsPreserveOtherMetadataLocks()
        {
            var root = new Folder { Name = "albums", LockedFields = new[] { MetadataFields.Overview } };
            var updates = 0;
            var manager = Stub<ILibraryManager>.Create((method, _) =>
            {
                if (method.Name == "GetItemById") return null;
                if (method.Name == "UpdateItem") { updates++; return null; }
                throw new InvalidOperationException(method.Name);
            });
            ImmichGallery.Label(manager, root, "Direct");
            Assert.Equal("Direct", root.Name);
            Assert.Contains(MetadataFields.Name, root.LockedFields);
            Assert.Contains(MetadataFields.Overview, root.LockedFields);
            ImmichGallery.Label(manager, root, "Direct");
            Assert.Equal(1, updates);
        }

        [Fact]
        public void GalleryBranchesReceiveDefaultArtworkWithoutReplacingCustomImages()
        {
            using var fixture = new Fixture();
            var directId = Guid.NewGuid();
            var exportId = Guid.NewGuid();
            var direct = new Folder { Path = fixture.Direct, Name = "albums" };
            var export = new Folder { Path = fixture.Export, Name = "albums" };
            var imageUpdates = 0;
            var manager = Stub<ILibraryManager>.Create((method, args) =>
            {
                if (method.Name == "GetNewItemId") return (string)args[0] == fixture.Direct ? directId : exportId;
                if (method.Name == "GetItemById") return args[0] is Guid id ? id == directId ? direct : export : null;
                if (method.Name == "UpdateItem") return null;
                if (method.Name == "UpdateImages") return ++imageUpdates;
                throw new InvalidOperationException(method.Name);
            });
            var gallery = new VirtualFolderInfo { Locations = new[] { fixture.Direct, fixture.Export } };
            var configuration = Path.Combine(fixture.Root, "configuration");
            ImmichGallery.LabelRoots(manager, gallery, fixture.Direct, configuration);
            Assert.EndsWith("DirectLibraryDeliveryWide.png", direct.GetImageInfo(ImageType.Primary, 0).Path);
            Assert.EndsWith("ExportLibraryDeliveryWide.png", export.GetImageInfo(ImageType.Primary, 0).Path);
            Assert.Equal(2, imageUpdates);
            var custom = Path.Combine(fixture.Root, "custom.png");
            direct.SetImage(new ItemImageInfo { Path = custom, Type = ImageType.Primary }, 0);
            ImmichGallery.LabelRoots(manager, gallery, fixture.Direct, configuration);
            Assert.Equal(custom, direct.GetImageInfo(ImageType.Primary, 0).Path);
            Assert.Equal(2, imageUpdates);
        }

        private sealed class Fixture : IDisposable
        {
            internal string Root { get; } = Path.Combine(Path.GetTempPath(), "immich-gallery-" + Guid.NewGuid().ToString("N"));
            internal string Direct => Path.Combine(Root, "configuration", "EmbyImmich", "DirectCatalog", "albums");
            internal string Output => Path.Combine(Root, "output");
            internal string Export => Path.Combine(Output, "albums");
            internal List<VirtualFolderInfo> Folders { get; } = new List<VirtualFolderInfo>();
            internal CreatedLibraries Receipts { get; }
            internal ILibraryManager Library { get; }
            internal ImmichGallery Gallery { get; }
            internal int Removes { get; private set; }

            internal Fixture()
            {
                Directory.CreateDirectory(Output);
                var configuration = Path.Combine(Root, "configuration");
                Directory.CreateDirectory(configuration);
                Receipts = new CreatedLibraries(Path.Combine(configuration, "ownership.json"));
                var item = new CollectionFolder { Id = Guid.NewGuid(), InternalId = 7 };
                Library = Stub<ILibraryManager>.Create((method, args) =>
                {
                    if (method.Name == "GetVirtualFolders") return Folders;
                    if (method.Name == "AddVirtualFolder")
                    {
                        var options = (LibraryOptions)args[2];
                        Folders.Add(new VirtualFolderInfo { ItemId = "7", Name = (string)args[0],
                            CollectionType = "", LibraryOptions = options,
                            Locations = options.PathInfos.Select(path => path.Path).ToArray() });
                        return item;
                    }
                    if (method.Name == "GetItemById") return item;
                    if (method.Name == "AddMediaPaths")
                    {
                        Folders[0].Locations = Folders[0].Locations.Concat(((MediaPathInfo[])args[1]).Select(path => path.Path)).ToArray();
                        return null;
                    }
                    if (method.Name == "RemoveMediaPath")
                    {
                        Folders[0].Locations = Folders[0].Locations.Where(path => path != (string)args[1]).ToArray();
                        return null;
                    }
                    if (method.Name == "RemoveVirtualFolder") { Removes++; Folders.Clear(); return null; }
                    if (method.Name == "GetItemList") return Array.Empty<BaseItem>();
                    throw new InvalidOperationException(method.Name);
                });
                Gallery = new ImmichGallery(Library, Receipts, Direct, Output);
            }

            public void Dispose()
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, true);
            }
        }
    }
}
