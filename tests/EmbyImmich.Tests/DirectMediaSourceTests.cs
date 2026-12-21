using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Users;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class DirectMediaSourceTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PublishedVideoSourceAllowsNormalLibraryPoliciesAndRevokesStaleSettings(bool allLibraries)
        {
            var album = Guid.NewGuid();
            var asset = Guid.NewGuid();
            var root = Path.Combine(Environment.CurrentDirectory, "source-catalog");
            var folder = new Folder { InternalId = 10, Path = Path.Combine(root, album.ToString("D")) };
            var settings = new ImmichConfiguration
            {
                ServerUrl = "https://immich.example", ApiKey = "secret",
                DirectAlbumIds = album.ToString("D"), EnableNativeDirect = true
            };
            var user = new User { InternalId = 42 };
            var policy = new UserPolicy { IsAdministrator = true, EnableMediaPlayback = true };
            var viewer = new User { InternalId = 43 };
            var viewerPolicy = new UserPolicy { EnableAllFolders = allLibraries,
                EnabledFolders = new[] { "10" }, EnableMediaPlayback = true };
            var users = Stub<IUserManager>.Create((method, arguments) =>
                method.Name == "GetUserById" ? user :
                method.Name == "GetUserPolicy" ? (ReferenceEquals(arguments[0], viewer) ? viewerPolicy : policy) :
                method.Name == "GetUserList" ? new[] { user, viewer } : throw new InvalidOperationException(method.Name));
            var library = Stub<ILibraryManager>.Create((method, _) =>
                method.Name == "GetItemById" ? folder :
                method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo>
                {
                    new VirtualFolderInfo { Name = DirectCatalog.LibraryName, ItemId = "10", Locations = new[] { root } }
                } : throw new InvalidOperationException(method.Name));
            var video = new Video
            {
                Id = Guid.NewGuid(), ParentId = 10, Container = "mp4",
                Path = DirectMediaReferences.GetMediaUrl(new Uri("http://localhost:8096/proxy"), album, asset,
                    ".mp4", DirectMediaReferences.Issue(settings, 42, album, asset))
            };
            var provider = new DirectMediaSourceProvider(library, users, root, () => settings);
            Assert.Empty(await provider.GetMediaSources(video, CancellationToken.None));
            Assert.Equal(allLibraries, viewerPolicy.EnableAllFolders);
            Assert.Equal("10", Assert.Single(viewerPolicy.EnabledFolders));
            Assert.DoesNotContain("secret", video.Path);
            settings.ApiKey = "rotated";
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.GetMediaSources(video, CancellationToken.None));
            settings.ApiKey = "secret";
            policy.IsDisabled = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.GetMediaSources(video, CancellationToken.None));
            Assert.Empty(await provider.GetMediaSources(new Photo(), CancellationToken.None));
            Assert.Equal("Video", video.GetClientTypeName());
        }

    }
}
