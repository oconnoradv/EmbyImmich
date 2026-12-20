using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.IO;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class ExportItemResolverTests
    {
        [Fact]
        public async Task NormalizationChangesPlaybackPathWithoutChangingTheNativeVideoIdentityOrAddingItems()
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-playback-resolver-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var albumId = Guid.NewGuid(); var assetId = Guid.NewGuid();
                var album = Path.Combine(root, "albums", "Holiday - " + albumId);
                Directory.CreateDirectory(album);
                var original = Path.Combine(album, assetId + ".mov");
                File.WriteAllText(original, "original");
                string hash;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(original))).Replace("-", "").ToLowerInvariant();
                var manifest = new ManagedExport.Manifest { Version = 2, Root = root, Server = "https://immich.example/api/",
                    Files = new List<ManagedExport.ManagedFile> { new ManagedExport.ManagedFile { AlbumId = albumId,
                        AlbumName = "Holiday", AssetId = assetId, Type = "VIDEO", Extension = ".mov", Hash = hash } } };
                File.WriteAllText(Path.Combine(root, ".embyimmich-manifest.json"), System.Text.Json.JsonSerializer.Serialize(manifest));
                var normalize = true;
                var resolver = Resolver(() => root, () => normalize);
                var parent = new Folder { Path = album, InternalId = 41 };
                var options = new LibraryOptions { ContentType = "", EnablePhotos = true };
                var entries = new List<FileSystemMetadata> { Entry(original, false) };
                var first = Assert.IsType<Video>(Assert.Single(resolver.ResolveMultiple(parent, entries,
                    new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null).Items));
                using (var client = new ImmichClient(new Uri("https://immich.example"), "test-key", false))
                    await new ManagedExport(client, root).NormalizeAlbumAsync(albumId, (input, output, report, token) =>
                    { File.WriteAllText(output, "playback"); return Task.CompletedTask; }, CancellationToken.None);
                var next = Assert.IsType<Video>(Assert.Single(resolver.ResolveMultiple(parent, entries,
                    new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null).Items));
                Assert.Equal(first.Id, next.Id); Assert.NotEqual(original, next.Path);
                Assert.Equal("playback", File.ReadAllText(next.Path)); Assert.Equal("original", File.ReadAllText(original));
                normalize = false;
                var disabled = Assert.IsType<Video>(Assert.Single(resolver.ResolveMultiple(parent, entries,
                    new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null).Items));
                Assert.Equal(first.Id, disabled.Id); Assert.Equal(original, disabled.Path);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void ManagedAlbumsUseGenericFoldersForMixedMediaBrowsing()
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-resolver-" + Guid.NewGuid().ToString("N"));
            var albums = Path.Combine(root, "albums");
            var album = Path.Combine(albums, "Holiday - a1111111-1111-4111-8111-111111111111");
            var photoOnly = Path.Combine(albums, "Photos only - b1111111-1111-4111-8111-111111111111");
            Directory.CreateDirectory(album);
            Directory.CreateDirectory(photoOnly);
            try
            {
                var resolver = Resolver(() => root);
                var options = new LibraryOptions { ContentType = "", EnablePhotos = true };
                var parent = new Folder { Path = albums, InternalId = 41 };
                var entries = new List<FileSystemMetadata> { Entry(album, true), Entry(photoOnly, true) };
                var folders = resolver.ResolveMultiple(parent,
                    entries,
                    new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null);
                Assert.Equal(2, folders.Items.Count);
                Assert.Equal("Holiday", Assert.IsType<Folder>(folders.Items[0]).Name);
                Assert.Equal("Photos only", Assert.IsType<Folder>(folders.Items[1]).Name);
                Assert.All(folders.Items, item =>
                {
                    Assert.NotEqual(Guid.Empty, item.Id);
                    Assert.Equal(parent.InternalId, item.ParentId);
                });
                Assert.Equal(2, folders.Items.Select(item => item.Id).Distinct().Count());
                var refreshed = resolver.ResolveMultiple(parent, entries,
                    new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null);
                Assert.Equal(folders.Items.Select(item => item.Id), refreshed.Items.Select(item => item.Id));
                var image = Path.Combine(album, "image.jpg");
                var video = Path.Combine(album, "video.mov");
                File.WriteAllText(image, "image");
                File.WriteAllText(video, "video");
                var mediaParent = new Folder { Path = album, InternalId = 42 };
                var mediaEntries = new List<FileSystemMetadata> { Entry(image, false), Entry(video, false) };
                var items = resolver.ResolveMultiple(mediaParent,
                    mediaEntries,
                    new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null);
                Assert.IsType<Photo>(items.Items[0]);
                Assert.IsType<Video>(items.Items[1]);
                Assert.All(items.Items, item =>
                {
                    Assert.NotEqual(Guid.Empty, item.Id);
                    Assert.Equal(mediaParent.InternalId, item.ParentId);
                });
                Assert.Equal(2, items.Items.Select(item => item.Id).Distinct().Count());
                var refreshedMedia = resolver.ResolveMultiple(mediaParent, mediaEntries,
                    new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null);
                Assert.Equal(items.Items.Select(item => item.Id), refreshedMedia.Items.Select(item => item.Id));
                Assert.Null(resolver.ResolveMultiple(new Folder { Path = root },
                    new List<FileSystemMetadata>(), new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null));
                options.ContentType = "movies";
                Assert.Null(resolver.ResolveMultiple(new Folder { Path = album },
                    new List<FileSystemMetadata>(), new List<FileSystemMetadata>(), options, Array.Empty<BaseItem>(), null));
            }
            finally { Directory.Delete(root, true); }
        }
        private static ExportItemResolver Resolver(Func<string> root, Func<bool> normalize = null)
        {
            var ids = new Dictionary<(string, Type), Guid>();
            var library = Stub<ILibraryManager>.Create((method, arguments) =>
            {
                if (method.Name != "GetNewItemId") throw new InvalidOperationException(method.Name);
                var key = ((string)arguments[0], (Type)arguments[1]);
                if (!ids.TryGetValue(key, out var id)) ids.Add(key, id = Guid.NewGuid());
                return id;
            });
            var fileSystem = Stub<IFileSystem>.Create((method, arguments) =>
                method.Name == "GetCreationTimeUtc" || method.Name == "GetLastWriteTimeUtc" ?
                    DateTimeOffset.UtcNow : throw new InvalidOperationException(method.Name));
            var configuration = Stub<IServerConfigurationManager>.Create((method, arguments) =>
                method.Name == "get_Configuration" ? new ServerConfiguration() :
                    method.Name == "GetConfiguration" && (string)arguments[0] == "metadata" ? new MetadataConfiguration() :
                    throw new InvalidOperationException(method.Name));
            return new ExportItemResolver(root, fileSystem, library, configuration, normalize);
        }
        private static FileSystemMetadata Entry(string path, bool directory) =>
            new FileSystemMetadata { FullName = path, Name = Path.GetFileName(path), IsDirectory = directory };
    }
}
