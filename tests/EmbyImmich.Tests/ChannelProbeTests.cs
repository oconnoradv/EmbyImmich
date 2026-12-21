using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EmbyImmich.ChannelProbe;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Users;
using Xunit;

namespace EmbyImmich.Tests
{
    public class ChannelProbeTests
    {
        [Fact]
        public async Task SyntheticFoldersDifferByUserAndUnknownUsersSeeNothing()
        {
            var admin = Channel(new UserPolicy { IsAdministrator = true });
            var viewer = Channel(new UserPolicy());
            var disabled = Channel(new UserPolicy { IsDisabled = true });
            Assert.Equal(new[] { "direct", "export" }, (await Items(admin, 1)).Items.Select(i => i.Id));
            Assert.Equal(new[] { "direct" }, (await Items(viewer, 1)).Items.Select(i => i.Id));
            Assert.Empty((await Items(admin, 0)).Items);
            Assert.Empty((await Items(disabled, 1)).Items);
            Assert.Empty((await Items(Channel(null), 1)).Items);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Items(viewer, 1, "export"));
        }

        [Fact]
        public async Task SyntheticPhotosUseOnlyTheProbeEndpointAndSupportPaging()
        {
            var channel = Channel(new UserPolicy());
            var all = await Items(channel, 1, "direct");
            Assert.Equal(2, all.TotalRecordCount);
            Assert.All(all.Items, item =>
            {
                Assert.Equal(ChannelMediaType.Photo, item.MediaType);
                Assert.Equal("http://127.0.0.1:8096/emby/EmbyImmichChannelProbe/Image", item.ImageUrl);
                Assert.Equal(item.ImageUrl, Assert.Single(item.MediaSources).Path);
            });
            var page = await channel.GetChannelItems(new InternalChannelItemQuery
            {
                UserId = 1, FolderId = "direct", StartIndex = 1, Limit = 1
            }, CancellationToken.None);
            Assert.Equal(2, page.TotalRecordCount);
            Assert.Equal("direct-photo-2", Assert.Single(page.Items).Id);
        }

        [Fact]
        public async Task ProbeArtworkIsEmbedded()
        {
            var attribute = (AuthenticatedAttribute)Attribute.GetCustomAttribute(
                typeof(GetProbeImage), typeof(AuthenticatedAttribute));
            Assert.True(attribute.AllowLocalOnly);
            var image = await Channel(new UserPolicy()).GetChannelImage(
                MediaBrowser.Model.Entities.ImageType.Primary, CancellationToken.None);
            using (image.Stream)
                Assert.Equal(0x89, image.Stream.ReadByte());
        }

        [Fact]
        public async Task RefreshIsAdministratorOnlyAndTargetsJustTheProbe()
        {
            var attribute = (AuthenticatedAttribute)Attribute.GetCustomAttribute(
                typeof(RefreshProbe), typeof(AuthenticatedAttribute));
            Assert.Equal("Admin", attribute.Roles);
            var channel = Channel(new UserPolicy { IsAdministrator = true });
            var called = false;
            var manager = Stub<IChannelManager>.Create((method, arguments) =>
            {
                if (method.Name == "GetChannel") return channel;
                if (method.Name == "RefreshChannelContent")
                {
                    Assert.Same(channel, arguments[0]);
                    Assert.Equal(2, arguments[1]);
                    Assert.Null(arguments[2]);
                    Assert.Equal(new[] { "direct", "export" },
                        Items(channel, 0).GetAwaiter().GetResult().Items.Select(item => item.Id));
                    called = true;
                    return Task.CompletedTask;
                }
                throw new InvalidOperationException(method.Name);
            });
            var service = new ProbeRefreshService(manager);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.Post(new RefreshProbe()));
            service.Request = Stub<IRequest>.Create((method, arguments) =>
                method.Name == "get_CancellationToken" ? CancellationToken.None :
                throw new InvalidOperationException(method.Name));
            await service.Post(new RefreshProbe());
            Assert.True(called);
            Assert.Empty((await Items(channel, 0)).Items);
        }

        [Fact]
        public async Task SyntheticGalleryScanRequiresAdminAndTheExactRegisteredPaths()
        {
            var attribute = (AuthenticatedAttribute)Attribute.GetCustomAttribute(
                typeof(ScanSyntheticGallery), typeof(AuthenticatedAttribute));
            Assert.Equal("Admin", attribute.Roles);
            var paths = Stub<IServerApplicationPaths>.Create((method, _) =>
                method.Name == "get_PluginConfigurationsPath" ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "plugins", "configurations") :
                throw new InvalidOperationException(method.Name));
            var configuration = Stub<IServerConfigurationManager>.Create((method, _) =>
                method.Name == "get_ApplicationPaths" ? paths : throw new InvalidOperationException(method.Name));
            var library = Stub<ILibraryManager>.Create((method, _) =>
                method.Name == "GetVirtualFolders" ? new System.Collections.Generic.List<MediaBrowser.Model.Entities.VirtualFolderInfo>
                {
                    new MediaBrowser.Model.Entities.VirtualFolderInfo
                    {
                        Name = "EmbyImmich synthetic gallery b049ab7e",
                        Locations = new[] { System.IO.Path.GetTempPath(), System.IO.Path.GetTempPath() }
                    }
                } : throw new InvalidOperationException("Unexpected library access: " + method.Name));
            var service = new ProbeGalleryScanService(library, Stub<IFileSystem>.Create((_, __) => null), configuration);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.Post(new ScanSyntheticGallery()));
            service.Request = Stub<IRequest>.Create((_, __) => throw new InvalidOperationException("Unexpected request access"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.Post(new ScanSyntheticGallery()));
        }

        [Fact]
        public void SyntheticResolverOnlyHandlesNamedTestFilesInTheRegisteredGallery()
        {
            var temp = Path.Combine(Path.GetTempPath(), "immich-gallery-probe-" + Guid.NewGuid().ToString("N"));
            var plugins = Path.Combine(temp, "plugins");
            var root = Path.Combine(plugins, "EmbyImmichGalleryProbe-b049ab7e");
            var direct = Path.Combine(root, "Direct", "albums");
            var export = Path.Combine(root, "Export", "albums");
            var album = Path.Combine(direct, "Synthetic Direct Album");
            Directory.CreateDirectory(album);
            try
            {
                var photo = Path.Combine(album, "direct-test.jpg");
                var video = Path.Combine(album, "direct-test.mp4");
                var other = Path.Combine(album, "unrelated.jpg");
                File.WriteAllText(photo, "synthetic photo");
                File.WriteAllText(video, "synthetic video");
                File.WriteAllText(other, "unrelated");
                var appPaths = Stub<IServerApplicationPaths>.Create((method, _) =>
                    method.Name == "get_PluginConfigurationsPath" ? Path.Combine(plugins, "configurations") :
                    throw new InvalidOperationException(method.Name));
                var config = Stub<IServerConfigurationManager>.Create((method, args) =>
                    method.Name == "get_ApplicationPaths" ? appPaths :
                    method.Name == "get_Configuration" ? new ServerConfiguration() :
                    method.Name == "GetConfiguration" && (string)args[0] == "metadata" ? new MetadataConfiguration() :
                    throw new InvalidOperationException(method.Name));
                var registered = false;
                var library = Stub<ILibraryManager>.Create((method, _) =>
                    method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo>
                    {
                        new VirtualFolderInfo { Name = "EmbyImmich synthetic gallery b049ab7e",
                            Locations = registered ? new[] { direct, export } : new[] { direct, temp } }
                    } : method.Name == "GetNewItemId" ? Guid.NewGuid() : throw new InvalidOperationException(method.Name));
                var fs = Stub<IFileSystem>.Create((method, _) =>
                    method.Name == "GetCreationTimeUtc" || method.Name == "GetLastWriteTimeUtc" ?
                    DateTimeOffset.UtcNow : throw new InvalidOperationException(method.Name));
                var resolver = new ProbeGalleryItemResolver(fs, library, config);
                var options = new LibraryOptions { ContentType = "" };
                var entries = new[] { photo, video, other }.Select(path =>
                    new FileSystemMetadata { FullName = path, Name = Path.GetFileName(path) }).ToList();
                var parent = new Folder { Path = album, InternalId = 42 };
                Assert.Null(resolver.ResolveMultiple(new Folder { Path = temp }, entries, null, options, null, null));
                Assert.Null(resolver.ResolveMultiple(parent, entries, null, options, null, null));
                registered = true;
                var result = resolver.ResolveMultiple(parent, entries, null, options, null, null);
                Assert.IsType<Photo>(result.Items[0]);
                Assert.IsType<Video>(result.Items[1]);
                Assert.Equal(other, Assert.Single(result.ExtraFiles).FullName);
            }
            finally { Directory.Delete(temp, true); }
        }

        private static Task<ChannelItemResult> Items(ProbeChannel channel, long user, string folder = null) =>
            channel.GetChannelItems(new InternalChannelItemQuery { UserId = user, FolderId = folder }, CancellationToken.None);

        private static ProbeChannel Channel(UserPolicy policy)
        {
            var users = Stub<IUserManager>.Create((method, arguments) =>
                method.Name == "GetUserById" ? new User() :
                method.Name == "GetUserPolicy" ? policy : throw new InvalidOperationException(method.Name));
            var host = Stub<IServerApplicationHost>.Create((method, arguments) =>
                method.Name == "GetLocalHostApiUrl" ? "http://127.0.0.1:8096/emby" :
                throw new InvalidOperationException(method.Name));
            var logger = Stub<ILogger>.Create((method, arguments) =>
                method.Name == "Info" ? null : throw new InvalidOperationException(method.Name));
            var logs = Stub<ILogManager>.Create((method, arguments) =>
                method.Name == "GetLogger" ? logger : throw new InvalidOperationException(method.Name));
            return new ProbeChannel(users, host, logs);
        }
    }
}
