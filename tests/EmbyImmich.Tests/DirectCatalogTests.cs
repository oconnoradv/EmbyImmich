using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.MediaInfo;
using System.Threading;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class DirectCatalogTests
    {
        private static readonly Guid AlbumId = Guid.Parse("a1111111-1111-4111-8111-111111111111");
        private static readonly Guid PhotoId = Guid.Parse("b1111111-1111-4111-8111-111111111111");
        private static readonly Guid VideoId = Guid.Parse("c1111111-1111-4111-8111-111111111111");

        [Theory]
        [InlineData("albums", true)]
        [InlineData("", false)]
        [InlineData("other", false)]
        [InlineData("multiple", false)]
        public void ReadinessUsesTheExactAlbumsLibraryLocation(string location, bool expected)
        {
            var root = Path.Combine(Environment.CurrentDirectory, "readiness-catalog");
            var albums = Path.Combine(root, "albums");
            var folder = new VirtualFolderInfo
            {
                Name = DirectCatalog.LibraryName, ItemId = "292", CollectionType = "",
                LibraryOptions = new LibraryOptions { EnablePhotos = true, CollapseSingleItemFolders = false },
                Locations = location == "multiple" ? new[] { albums, Path.Combine(root, "other") } :
                    new[] { string.IsNullOrEmpty(location) ? root : Path.Combine(root, location) }
            };
            var library = Stub<ILibraryManager>.Create((method, _) =>
                method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo> { folder } :
                throw new InvalidOperationException(method.Name));
            Assert.Equal(expected, DirectCatalog.FindLibrary(library, albums) != null);
        }

        [Theory]
        [InlineData(".mp4", "mp4")]
        [InlineData(".avi", "avi")]
        public void MetadataAnchorsResolveStablePhotoAndVideoItemsUnderTheAlbumFolder(string extension, string container)
        {
            var root = Path.Combine(Environment.CurrentDirectory, "direct-catalog-test-" + Guid.NewGuid().ToString("N"));
            var albumsPath = Path.Combine(root, "albums");
            var albumPath = Path.Combine(albumsPath, AlbumId.ToString("D"));
            Directory.CreateDirectory(albumPath);
            try
            {
                var settings = new ImmichConfiguration
                {
                    ServerUrl = "https://immich.example",
                    ApiKey = "server-secret",
                    DirectAlbumIds = AlbumId.ToString("D"),
                    EnableNativeDirect = true
                };
                var baseUrl = new Uri("http://localhost:8096/emby");
                var album = new DirectAlbumMetadata { Id = AlbumId, Name = "Holiday", Owner = 42 };
                var photo = Asset(PhotoId, "image.jpg", "IMAGE", ".jpg", settings, baseUrl);
                var video = Asset(VideoId, "clip" + extension, "VIDEO", extension, settings, baseUrl);
                video.ContentType = container == "avi" ? "video/x-msvideo" : "video/mp4";
                video.Container = container;
                video.RunTimeTicks = TimeSpan.FromSeconds(5).Ticks;
                video.MediaStreams = new List<MediaStream>
                {
                    new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080 }
                };
                Write(Path.Combine(albumPath, DirectCatalog.AlbumMetadataName), album);
                var photoPath = Path.Combine(albumPath, PhotoId.ToString("D") + DirectCatalog.AssetMetadataExtension);
                var videoPath = Path.Combine(albumPath, VideoId.ToString("D") + DirectCatalog.AssetMetadataExtension);
                Write(photoPath, photo);
                Write(videoPath, video);

                var ids = new Dictionary<(string, Type), Guid>();
                var library = Stub<ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name != "GetNewItemId") throw new InvalidOperationException(method.Name);
                    var key = ((string)arguments[0], (Type)arguments[1]);
                    if (!ids.TryGetValue(key, out var id)) ids.Add(key, id = Guid.NewGuid());
                    return id;
                });
                var fileSystem = Stub<IFileSystem>.Create((method, _) =>
                    method.Name == "GetCreationTimeUtc" || method.Name == "GetLastWriteTimeUtc"
                        ? DateTimeOffset.UtcNow
                        : throw new InvalidOperationException(method.Name));
                var configuration = Stub<IServerConfigurationManager>.Create((method, arguments) =>
                    method.Name == "get_Configuration" ? new ServerConfiguration() :
                    method.Name == "GetConfiguration" && (string)arguments[0] == "metadata"
                        ? new MetadataConfiguration()
                        : throw new InvalidOperationException(method.Name));
                var resolver = new DirectCatalogItemResolver(root, fileSystem, library, configuration);
                var options = new LibraryOptions { ContentType = "", EnablePhotos = true };
                var rootParent = new Folder { Path = albumsPath, InternalId = 41 };
                var folder = Assert.IsType<Folder>(Assert.Single(resolver.ResolveMultiple(rootParent,
                    new List<FileSystemMetadata> { Entry(albumPath, true) }, new List<FileSystemMetadata>(),
                    options, Array.Empty<BaseItem>(), null).Items));
                Assert.Equal("Holiday", folder.Name);
                Assert.NotEqual(Guid.Empty, folder.Id);
                Assert.Equal(41, folder.ParentId);
                folder.InternalId = 42;

                var mediaEntries = new List<FileSystemMetadata> { Entry(photoPath, false), Entry(videoPath, false) };
                var result = resolver.ResolveMultiple(folder, mediaEntries, new List<FileSystemMetadata>(),
                    options, Array.Empty<BaseItem>(), null);
                var photoItem = Assert.IsType<Photo>(result.Items.Single(item => item.Id == library.GetNewItemId(photoPath, typeof(Photo))));
                var videoItem = Assert.IsType<Video>(result.Items.Single(item => item.Id == library.GetNewItemId(videoPath, typeof(Video))));
                Assert.Equal(42, photoItem.ParentId);
                Assert.Equal(42, videoItem.ParentId);
                Assert.NotEqual(photo.MediaUrl, photoItem.GetImageInfo(ImageType.Primary, 0)?.Path);
                Assert.Equal(photo.MediaUrl, photoItem.Path);
                Assert.Equal(video.MediaUrl, videoItem.Path);
                Assert.Equal("Video", videoItem.GetClientTypeName());
                Assert.Equal(container, videoItem.Container);
                Assert.Equal(video.RunTimeTicks, videoItem.RunTimeTicks);
                Assert.Equal("h264", Assert.Single(videoItem.MediaStreams).Codec);
                Assert.NotEqual(Guid.Empty, photoItem.Id);
                Assert.NotEqual(Guid.Empty, videoItem.Id);
                var presentationKey = typeof(BaseItem).GetMethod("GetDefaultPresentationUniqueKey",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotEqual(presentationKey.Invoke(photoItem, null), presentationKey.Invoke(videoItem, null));

                var refreshed = resolver.ResolveMultiple(folder, mediaEntries, new List<FileSystemMetadata>(),
                    options, Array.Empty<BaseItem>(), null);
                Assert.Equal(result.Items.Select(item => item.Id), refreshed.Items.Select(item => item.Id));
                Assert.Equal(3, Directory.GetFiles(albumPath).Length);
                Assert.All(Directory.GetFiles(albumPath), path =>
                    Assert.EndsWith(".json", path, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("album")]
        [InlineData("photo")]
        [InlineData("video")]
        [InlineData("cached-photo")]
        [InlineData("wrong-photo-source")]
        public void IndexVerificationUsesOrdinaryGroupedUserBrowsingAndRejectsMissingItems(string missing)
        {
            var root = Path.Combine(Environment.CurrentDirectory, "catalog-index");
            var directory = Path.Combine(root, AlbumId.ToString("D"));
            var physical = new Folder { Id = Guid.NewGuid(), InternalId = 10, Path = root };
            var folder = new Folder { Id = Guid.NewGuid(), InternalId = 11, ParentId = 10, Path = directory, Name = "Holiday" };
            var secondAlbumId = Guid.NewGuid();
            var secondFolder = new Folder
            {
                Id = Guid.NewGuid(), InternalId = 12, ParentId = 10,
                Path = Path.Combine(root, secondAlbumId.ToString("D")), Name = "Holiday"
            };
            var photo = new Photo
            {
                Id = Guid.NewGuid(), ParentId = 11,
                Path = "http://localhost/photo",
                ImageInfos = new[] { new ItemImageInfo { Path = "http://localhost/photo", Type = ImageType.Primary } }
            };
            var video = new Video { Id = Guid.NewGuid(), ParentId = 11, Path = "http://localhost/video" };
            if (missing == "cached-photo") photo.ImageInfos[0].Path = Path.Combine(root, "cached-primary.jpg");
            if (missing == "wrong-photo-source") photo.Path = Path.Combine(root, "metadata.json");
            var owner = new User { InternalId = 42 };
            var albums = new[]
            {
                new DirectAlbumMetadata
                {
                    Id = AlbumId,
                    Assets = new List<DirectAssetMetadata>
                    {
                        new DirectAssetMetadata { Id = PhotoId, Type = "IMAGE", MediaUrl = "http://localhost/photo" },
                        new DirectAssetMetadata { Id = VideoId, Type = "VIDEO", MediaUrl = "http://localhost/video" }
                    }
                },
                new DirectAlbumMetadata { Id = secondAlbumId, Name = "Holiday" }
            };
            var calls = 0;
            var library = Stub<ILibraryManager>.Create((method, arguments) =>
            {
                if (method.Name == "GetNewItemId")
                {
                    var key = (string)arguments[0];
                    if (key == root) return physical.Id;
                    if (key == directory) return folder.Id;
                    if (key == secondFolder.Path) return secondFolder.Id;
                    return (Type)arguments[1] == typeof(Photo) ? photo.Id : video.Id;
                }
                if (method.Name == "GetItemById") return physical;
                if (method.Name == "GetItemList")
                {
                    var query = (InternalItemsQuery)arguments[0];
                    Assert.Same(owner, query.User);
                    Assert.True(query.GroupByPresentationUniqueKey);
                    Assert.False(query.Recursive);
                    Assert.True(query.IncludeItemTypes == null || query.IncludeItemTypes.Length == 0);
                    calls++;
                    if (query.Parent == physical) return missing == "album" ? new BaseItem[] { folder } :
                        new BaseItem[] { folder, secondFolder };
                    if (query.Parent == secondFolder) return Array.Empty<BaseItem>();
                    Assert.Same(folder, query.Parent);
                    return new BaseItem[] { photo, video }.Where(item =>
                        missing == "photo" ? item != photo : missing == "video" ? item != video : true).ToArray();
                }
                throw new InvalidOperationException(method.Name);
            });
            if (missing == null || missing == "cached-photo")
            {
                DirectCatalog.VerifyIndex(library, owner, root, albums, CancellationToken.None);
                Assert.Equal(3, calls);
            }
            else
                Assert.Throws<InvalidOperationException>(() =>
                    DirectCatalog.VerifyIndex(library, owner, root, albums, CancellationToken.None));
        }

        private static DirectAssetMetadata Asset(Guid id, string name, string type, string extension,
            ImmichConfiguration settings, Uri baseUrl)
        {
            return new DirectAssetMetadata
            {
                AlbumId = AlbumId,
                Id = id,
                Name = name,
                Type = type,
                ContentType = type == "IMAGE" ? "image/jpeg" : "video/mp4",
                Owner = 42,
                MediaUrl = DirectMediaReferences.GetMediaUrl(baseUrl, AlbumId, id, extension,
                    DirectMediaReferences.Issue(settings, 42, AlbumId, id))
            };
        }

        private static void Write<T>(string path, T value) => File.WriteAllText(path, JsonSerializer.Serialize(value));

        private static FileSystemMetadata Entry(string path, bool directory) =>
            new FileSystemMetadata { FullName = path, Name = Path.GetFileName(path), IsDirectory = directory };
    }
}
