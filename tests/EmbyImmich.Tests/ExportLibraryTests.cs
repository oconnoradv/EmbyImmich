using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class ExportLibraryTests
    {
        [Theory]
        [InlineData("new", false)]
        [InlineData("existing", true)]
        [InlineData("custom", false)]
        [InlineData("unowned", false)]
        public void BrandsOnlyTheOwnedTopLevelExportLibraryAndPreservesCustomArtwork(string mode, bool guidId)
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-export-artwork-" + Guid.NewGuid().ToString("N"));
            var albums = Path.Combine(root, "albums");
            var configurationRoot = Path.Combine(root, "configuration");
            Directory.CreateDirectory(albums);
            Directory.CreateDirectory(configurationRoot);
            try
            {
                var item = new CollectionFolder { Id = Guid.NewGuid(), InternalId = 7 };
                var itemId = guidId ? item.Id.ToString("D") : "7";
                var folder = new VirtualFolderInfo { Name = "Export", ItemId = itemId, CollectionType = "",
                    Locations = new[] { albums }, LibraryOptions = new LibraryOptions
                    { EnablePhotos = true, CollapseSingleItemFolders = false } };
                var folders = new List<VirtualFolderInfo>();
                if (mode != "new") folders.Add(folder);
                var receipts = new CreatedLibraries(Path.Combine(configurationRoot, "ownership.json"));
                if (mode == "existing" || mode == "custom") receipts.Record("Export", folder, albums);
                var custom = Path.Combine(root, "custom.png");
                if (mode == "custom")
                {
                    File.WriteAllText(custom, "custom");
                    item.SetImage(new ItemImageInfo { Path = custom, Type = ImageType.Primary }, 0);
                }
                var creates = 0;
                var updates = 0;
                var library = Stub<ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name == "GetVirtualFolders") return folders;
                    if (method.Name == "AddVirtualFolder")
                    {
                        creates++;
                        folder.Name = (string)arguments[0];
                        folder.LibraryOptions = (LibraryOptions)arguments[2];
                        folders.Add(folder); return item;
                    }
                    if (method.Name == "GetItemById")
                    {
                        Assert.Equal(itemId, arguments[0] is Guid id ? id.ToString("D") : arguments[0].ToString());
                        return item;
                    }
                    if (method.Name == "UpdateImages") { Assert.Same(item, arguments[0]); updates++; return null; }
                    throw new InvalidOperationException(method.Name);
                });
                var service = new ExportLibraryService(library, receipts, configurationRoot);
                var result = service.CreateForRoot(root);
                Assert.Equal(mode == "new", result.Created);
                Assert.Equal(mode == "new" ? 1 : 0, creates);
                Assert.Equal(mode == "new" || mode == "existing" ? 1 : 0, updates);
                if (mode == "custom") Assert.Equal(custom, item.GetImageInfo(ImageType.Primary, 0).Path);
                else if (mode == "unowned") Assert.Null(item.GetImageInfo(ImageType.Primary, 0));
                else
                {
                    Assert.EndsWith("ExportLibraryDeliveryWide.png", item.GetImageInfo(ImageType.Primary, 0).Path);
                    Assert.True(File.Exists(item.GetImageInfo(ImageType.Primary, 0).Path));
                    service.CreateForRoot(root);
                    Assert.Equal(1, updates);
                    Assert.Equal(mode == "new" ? 1 : 0, creates);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void CreatesOneMixedLibraryAndDoesNotDuplicateIt()
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-library-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "albums"));
            Directory.CreateDirectory(Path.Combine(root, "photos"));
            Directory.CreateDirectory(Path.Combine(root, "videos"));
            try
            {
                var folders = new List<VirtualFolderInfo>();
                var creates = 0;
                var manager = Stub<ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name == "GetVirtualFolders") return folders;
                    if (method.Name == "AddVirtualFolder")
                    {
                        creates++;
                        Assert.Equal("", arguments[1]);
                        var options = Assert.IsType<LibraryOptions>(arguments[2]);
                        Assert.True(options.EnablePhotos);
                        Assert.False(options.CollapseSingleItemFolders);
                        Assert.Equal(Path.Combine(root, "albums"), Assert.Single(options.PathInfos).Path);
                        folders.Add(new VirtualFolderInfo
                        {
                            Name = (string)arguments[0], CollectionType = "",
                            LibraryOptions = options,
                            Locations = Array.ConvertAll(options.PathInfos, path => path.Path)
                        });
                        return null;
                    }
                    throw new InvalidOperationException(method.Name);
                });
                var service = new ExportLibraryService(manager);
                Assert.True(service.CreateForRoot(root).Created);
                Assert.False(service.CreateForRoot(root).Created);
                Assert.True(service.IsReadyForRoot(root));
                Assert.Equal(1, creates);
                folders[0].Locations = new[] { root };
                Assert.False(service.CreateForRoot(root).Created);
                Assert.Equal(1, creates);
                folders[0].CollectionType = "movies";
                Assert.Throws<InvalidOperationException>(() => service.CreateForRoot(root));
                Assert.Equal(1, creates);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void CreationRecordsOwnershipButReusingAnExistingLibraryDoesNotAdoptIt()
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-library-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "albums"));
            try
            {
                var folders = new List<VirtualFolderInfo>();
                var manager = Stub<ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name == "GetVirtualFolders") return folders;
                    if (method.Name == "AddVirtualFolder")
                    {
                        var options = (LibraryOptions)arguments[2];
                        folders.Add(new VirtualFolderInfo { Name = (string)arguments[0], ItemId = "7",
                            CollectionType = "", Locations = new[] { Path.Combine(root, "albums") }, LibraryOptions = options });
                        return null;
                    }
                    throw new InvalidOperationException(method.Name);
                });
                var receipts = new CreatedLibraries(Path.Combine(root, "ownership.json"));
                Assert.True(new ExportLibraryService(manager, receipts).CreateForRoot(root).Created);
                Assert.Equal("7", Assert.Single(new CreatedLibraries(Path.Combine(root, "ownership.json")).Read()).ItemId);
                var other = new CreatedLibraries(Path.Combine(root, "other-ownership.json"));
                Assert.False(new ExportLibraryService(manager, other).CreateForRoot(root).Created);
                Assert.Empty(other.Read());
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void ExistingLibraryWithIncorrectPhotoOptionsIsNotSilentlyModified()
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-library-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "albums"));
            try
            {
                var folder = new VirtualFolderInfo
                {
                    Name = "Existing", CollectionType = "", Locations = new[] { Path.Combine(root, "albums") },
                    LibraryOptions = new LibraryOptions { EnablePhotos = false }
                };
                var manager = Stub<ILibraryManager>.Create((method, _) => method.Name == "GetVirtualFolders" ?
                    new List<VirtualFolderInfo> { folder } : throw new InvalidOperationException("Library must not be changed"));
                var service = new ExportLibraryService(manager);
                Assert.False(service.IsReadyForRoot(root));
                Assert.Throws<InvalidOperationException>(() => service.CreateForRoot(root));
                Assert.False(folder.LibraryOptions.EnablePhotos);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void UsesConfiguredNameForCreationAndRejectsAnUnrelatedNameCollision()
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-library-name-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "albums"));
            try
            {
                var folders = new List<VirtualFolderInfo>();
                var creates = 0;
                var manager = Stub<ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name == "GetVirtualFolders") return folders;
                    if (method.Name == "AddVirtualFolder")
                    {
                        creates++;
                        Assert.Equal("Family photos", arguments[0]);
                        var options = (LibraryOptions)arguments[2];
                        folders.Add(new VirtualFolderInfo { Name = (string)arguments[0], CollectionType = "",
                            ItemId = "9", Locations = Array.ConvertAll(options.PathInfos, path => path.Path),
                            LibraryOptions = options });
                        return null;
                    }
                    throw new InvalidOperationException(method.Name);
                });
                var service = new ExportLibraryService(manager);
                Assert.Equal("Family photos", service.CreateForRoot(root, true, "Family photos").Name);
                Assert.False(service.CreateForRoot(root, true, "Family photos").Created);
                Assert.Equal(1, creates);

                folders.Clear();
                folders.Add(new VirtualFolderInfo { Name = "immich EXPORTS", ItemId = "10",
                    Locations = new[] { Path.Combine(root, "unrelated") } });
                Assert.Throws<InvalidOperationException>(() => service.CreateForRoot(root, true, "Immich exports"));
                Assert.Single(folders);
                Assert.Equal(1, creates);
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
