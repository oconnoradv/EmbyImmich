using System;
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
                Assert.EndsWith("DirectLibraryDelivery.png", item.GetImageInfo(ImageType.Primary, 0).Path);
                Assert.Equal(ImageType.Primary, Assert.Single(item.ImageInfos).Type);
                Assert.True(File.Exists(item.ImageInfos[0].Path));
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
        [InlineData(false)]
        [InlineData(true)]
        public void OnlyReplacesAnExactLegacyBundledDefault(bool modified)
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-legacy-artwork-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "EmbyImmich"));
            try
            {
                var old = Path.Combine(root, "EmbyImmich", "DirectLibrary.png");
                using (var resource = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.DirectLibrary.png"))
                using (var output = File.Create(old)) resource.CopyTo(output);
                if (modified) File.WriteAllText(old, "custom artwork at the old default path");
                var item = new Folder();
                item.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = old }, 0);
                var updates = 0;
                var library = Stub<ILibraryManager>.Create((method, _) =>
                    method.Name == "UpdateImages" ? ++updates : throw new InvalidOperationException(method.Name));
                LibraryArtwork.ApplyIfMissing(library, item, root, "Direct");
                Assert.Equal(modified ? 0 : 1, updates);
                if (modified) Assert.Equal(old, item.GetImageInfo(ImageType.Primary, 0).Path);
                else Assert.EndsWith("DirectLibraryDelivery.png", item.GetImageInfo(ImageType.Primary, 0).Path);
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
