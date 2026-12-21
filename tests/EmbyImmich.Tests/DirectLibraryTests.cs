using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class DirectLibraryTests
    {
        [Fact]
        public void ProposedImmichParentHasItsOwnWideArtwork()
        {
            using var source = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.ImmichLibrary.png");
            Assert.NotNull(source);
            var header = new byte[24];
            Assert.Equal(header.Length, source.Read(header, 0, header.Length));
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, header.AsSpan(0, 8).ToArray());
            Assert.Equal(1792, BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4)));
            Assert.Equal(1024, BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4)));
        }

        [Fact]
        public void CreatesConfiguredDirectLibraryAndKeepsItsOwnershipAndArtworkOnReuse()
        {
            var configurationRoot = Path.Combine(Path.GetTempPath(), "immich-direct-library-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(configurationRoot);
            try
            {
                var albums = Path.Combine(configurationRoot, "catalog", "albums");
                Directory.CreateDirectory(albums);
                var folders = new List<VirtualFolderInfo>();
                var item = new Folder { Id = Guid.NewGuid(), InternalId = 7 };
                var creates = 0;
                var imageUpdates = 0;
                var manager = Stub<ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name == "GetVirtualFolders") return folders;
                    if (method.Name == "AddVirtualFolder")
                    {
                        creates++;
                        Assert.Equal("Direct family albums", arguments[0]);
                        var options = (MediaBrowser.Model.Configuration.LibraryOptions)arguments[2];
                        folders.Add(new VirtualFolderInfo { Name = (string)arguments[0], ItemId = "7",
                            CollectionType = "", LibraryOptions = options,
                            Locations = Array.ConvertAll(options.PathInfos, path => path.Path) });
                        return null;
                    }
                    if (method.Name == "GetItemById") return item;
                    if (method.Name == "UpdateImages") { imageUpdates++; return null; }
                    throw new InvalidOperationException(method.Name);
                });
                var catalog = CreateCatalog(manager, configurationRoot);

                catalog.EnsureLibrary(albums, "Direct family albums");
                Assert.Equal("Direct family albums", Assert.Single(folders).Name);
                Assert.Equal(albums, Assert.Single(folders[0].Locations));
                Assert.True(folders[0].LibraryOptions.EnablePhotos);
                Assert.False(folders[0].LibraryOptions.CollapseSingleItemFolders);
                Assert.Equal(1, creates);
                Assert.Equal(1, imageUpdates);
                item.ImageInfos = Array.Empty<ItemImageInfo>();
                catalog.EnsureLibrary(albums, "Direct family albums");
                Assert.Equal(1, creates);
                Assert.Equal(2, imageUpdates);
                Assert.EndsWith("DirectLibraryDeliveryWide.png", item.GetImageInfo(ImageType.Primary, 0).Path);
                Assert.Equal(ImageType.Primary, Assert.Single(item.ImageInfos).Type);
                Assert.True(File.Exists(item.ImageInfos[0].Path));
                var imageBytes = File.ReadAllBytes(item.ImageInfos[0].Path);
                Assert.Equal(1792, BinaryPrimitives.ReadInt32BigEndian(imageBytes.AsSpan(16, 4)));
                Assert.Equal(1024, BinaryPrimitives.ReadInt32BigEndian(imageBytes.AsSpan(20, 4)));
                Assert.NotEmpty(new CreatedLibraries(Path.Combine(configurationRoot, "EmbyImmich.libraries.json")).Read());

                catalog.EnsureLibrary(albums, "Changed Direct name");
                Assert.Equal("Direct family albums", folders[0].Name);
                Assert.Equal(1, creates);
                Assert.Equal(2, imageUpdates);
            }
            finally { Directory.Delete(configurationRoot, true); }
        }

        [Fact]
        public void DoesNotAdoptOrChangeAnUntrackedLibraryAtTheDirectPath()
        {
            var configurationRoot = Path.Combine(Path.GetTempPath(), "immich-direct-collision-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(configurationRoot);
            try
            {
                var albums = Path.Combine(configurationRoot, "catalog", "albums");
                Directory.CreateDirectory(albums);
                var folder = new VirtualFolderInfo { Name = "Personal photos", ItemId = "11", CollectionType = "",
                    Locations = new[] { albums }, LibraryOptions = new MediaBrowser.Model.Configuration.LibraryOptions
                    { EnablePhotos = true, CollapseSingleItemFolders = false } };
                var updates = 0;
                var manager = Stub<ILibraryManager>.Create((method, _) =>
                    method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo> { folder } :
                    method.Name == "UpdateImages" ? ++updates :
                    throw new InvalidOperationException(method.Name));
                var catalog = CreateCatalog(manager, configurationRoot);

                Assert.Throws<InvalidOperationException>(() => catalog.EnsureLibrary(albums, "Direct family albums"));
                Assert.Equal("Personal photos", folder.Name);
                Assert.Equal(0, updates);
            }
            finally { Directory.Delete(configurationRoot, true); }
        }

        [Fact]
        public void KeepsExistingDirectLibraryArtwork()
        {
            var configurationRoot = Path.Combine(Path.GetTempPath(), "immich-direct-artwork-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(configurationRoot);
            try
            {
                var existingArtwork = Path.Combine(configurationRoot, "custom-cover.png");
                File.WriteAllBytes(existingArtwork, new byte[] { 1, 2, 3 });
                var item = new Folder();
                item.SetImage(new ItemImageInfo { Path = existingArtwork, Type = ImageType.Primary }, 0);
                var updates = 0;
                var library = Stub<ILibraryManager>.Create((method, _) =>
                    method.Name == "UpdateImages" ? ++updates :
                    throw new InvalidOperationException(method.Name));

                LibraryArtwork.ApplyIfMissing(library, item, configurationRoot, "Direct");

                Assert.Equal(existingArtwork, item.GetImageInfo(ImageType.Primary, 0).Path);
                Assert.Equal(0, updates);
                Assert.False(File.Exists(Path.Combine(configurationRoot, "EmbyImmich", "DirectLibrary.png")));
            }
            finally { Directory.Delete(configurationRoot, true); }
        }

        [Theory]
        [InlineData("Direct", "DirectLibrary.png", false)]
        [InlineData("Direct", "DirectLibrary.png", true)]
        [InlineData("Direct", "DirectLibraryDelivery.png", false)]
        [InlineData("Direct", "DirectLibraryDelivery.png", true)]
        [InlineData("Export", "ExportLibraryDelivery.png", false)]
        [InlineData("Export", "ExportLibraryDelivery.png", true)]
        public void OnlyReplacesAnExactLegacyBundledDefault(string kind, string legacyName, bool modified)
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-legacy-artwork-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "EmbyImmich"));
            try
            {
                var old = Path.Combine(root, "EmbyImmich", legacyName);
                using (var resource = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources." + legacyName))
                using (var output = File.Create(old)) resource.CopyTo(output);
                if (modified) File.WriteAllText(old, "custom artwork at the old default path");
                var item = new Folder();
                item.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = old }, 0);
                var updates = 0;
                var library = Stub<ILibraryManager>.Create((method, _) =>
                    method.Name == "UpdateImages" ? ++updates : throw new InvalidOperationException(method.Name));
                LibraryArtwork.ApplyIfMissing(library, item, root, kind);
                Assert.Equal(modified ? 0 : 1, updates);
                if (modified) Assert.Equal(old, item.GetImageInfo(ImageType.Primary, 0).Path);
                else
                {
                    Assert.EndsWith(kind + "LibraryDeliveryWide.png", item.GetImageInfo(ImageType.Primary, 0).Path);
                    var imageBytes = File.ReadAllBytes(item.GetImageInfo(ImageType.Primary, 0).Path);
                    Assert.Equal(1792, BinaryPrimitives.ReadInt32BigEndian(imageBytes.AsSpan(16, 4)));
                    Assert.Equal(1024, BinaryPrimitives.ReadInt32BigEndian(imageBytes.AsSpan(20, 4)));
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void ResetDeletesOnlyUnmodifiedUnreferencedBundledArtwork()
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-reset-artwork-" + Guid.NewGuid().ToString("N"));
            var directory = Path.Combine(root, "EmbyImmich");
            Directory.CreateDirectory(directory);
            try
            {
                var bundled = Path.Combine(directory, "DirectLibraryDeliveryWide.png");
                using (var source = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.DirectLibraryDeliveryWide.png"))
                using (var target = File.Create(bundled)) source.CopyTo(target);
                var modified = Path.Combine(directory, "ExportLibraryDeliveryWide.png");
                File.WriteAllText(modified, "custom image");
                var unrelated = Path.Combine(directory, "keep.jpg");
                File.WriteAllText(unrelated, "unmanaged");
                var library = Stub<ILibraryManager>.Create((method, _) => method.Name == "GetVirtualFolders" ?
                    new List<VirtualFolderInfo>() : throw new InvalidOperationException(method.Name));
                var message = LibraryArtwork.ResetDefaults(root, library);
                Assert.False(File.Exists(bundled));
                Assert.Equal("custom image", File.ReadAllText(modified));
                Assert.Equal("unmanaged", File.ReadAllText(unrelated));
                Assert.Contains("retained", message);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void ResetRetainsBundledArtworkReferencedByAnotherLibrary()
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-reset-artwork-" + Guid.NewGuid().ToString("N"));
            var directory = Path.Combine(root, "EmbyImmich");
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "DirectLibraryDeliveryWide.png");
                using (var source = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.DirectLibraryDeliveryWide.png"))
                using (var target = File.Create(path)) source.CopyTo(target);
                var item = new Folder { InternalId = 10 };
                item.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = path }, 0);
                var library = Stub<ILibraryManager>.Create((method, _) => method.Name == "GetVirtualFolders" ?
                    (object)new List<VirtualFolderInfo> { new VirtualFolderInfo { ItemId = "10" } } :
                    method.Name == "GetItemById" ? item : throw new InvalidOperationException(method.Name));
                Assert.Contains("retained", LibraryArtwork.ResetDefaults(root, library));
                Assert.True(File.Exists(path));
            }
            finally { Directory.Delete(root, true); }
        }

        private static DirectCatalog CreateCatalog(ILibraryManager library, string configurationRoot)
        {
            var paths = Stub<IServerApplicationPaths>.Create((method, _) =>
                method.Name == "get_PluginConfigurationsPath" ? configurationRoot :
                throw new InvalidOperationException(method.Name));
            var configuration = Stub<IServerConfigurationManager>.Create((method, _) =>
                method.Name == "get_ApplicationPaths" ? paths :
                throw new InvalidOperationException(method.Name));
            return new DirectCatalog(library, Stub<IUserManager>.Create((_, __) => null),
                Stub<IFileSystem>.Create((_, __) => null), configuration,
                Stub<IServerApplicationHost>.Create((_, __) => null),
                (DirectMediaVerification)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DirectMediaVerification)));
        }
    }
}
