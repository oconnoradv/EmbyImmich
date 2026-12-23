using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Users;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class DirectMediaTests
    {
        private static readonly Guid Album = Guid.Parse("a1111111-1111-4111-8111-111111111111");
        private static readonly Guid Asset = Guid.Parse("b1111111-1111-4111-8111-111111111111");

        private static ImmichConfiguration Settings() => new ImmichConfiguration
        {
            ServerUrl = "https://immich.example",
            ApiKey = "server-secret",
            DirectAlbumIds = Album.ToString("D"),
            EnableNativeDirect = true,
            EmbyPublicUrl = "http://127.0.0.1:8096/custom/emby"
        };

        [Fact]
        public void UnsupportedFormatReportsTypeAndExtensionWithoutFilename()
        {
            var error = Assert.Throws<InvalidDataException>(() => DirectMediaService.ContentType(
                new ImmichAsset { Type = "VIDEO", OriginalFileName = "private-family-video.unknown" }));
            Assert.Contains("VIDEO .unknown", error.Message);
            Assert.DoesNotContain("private-family-video", error.Message);
            var unknown = Assert.Throws<InvalidDataException>(() => DirectMediaService.ContentType(
                new ImmichAsset { Type = "unexpected-private-type", OriginalFileName = "private.invalid-extension" }));
            Assert.Contains("unknown type (unknown extension)", unknown.Message);
            Assert.DoesNotContain("private", unknown.Message);
        }

        [Theory]
        [InlineData("clip.avi")]
        [InlineData("clip.AVI")]
        public void AviVideoUsesItsOriginalMediaTypeAndCannotMasqueradeAsAPhoto(string filename)
        {
            Assert.Equal("video/x-msvideo", DirectMediaService.ContentType(
                new ImmichAsset { Type = "VIDEO", OriginalFileName = filename }));
            Assert.Throws<InvalidDataException>(() => DirectMediaService.ContentType(
                new ImmichAsset { Type = "IMAGE", OriginalFileName = filename }));
        }

        [Fact]
        public void ReferenceIsStableAcrossRestartAndHasNoProcessExpiry()
        {
            var settings = Settings();
            var createdBeforeRestart = DirectMediaReferences.Issue(settings, 42, Album, Asset);
            var restoredSettings = JsonSerializer.Deserialize<ImmichConfiguration>(JsonSerializer.Serialize(settings));
            var createdAfterRestart = DirectMediaReferences.Issue(restoredSettings, 42, Album, Asset);

            Assert.Equal(createdBeforeRestart, createdAfterRestart);
            Assert.DoesNotContain(settings.ApiKey, createdAfterRestart);
            Assert.Equal(42, DirectMediaReferences.Validate(restoredSettings, Album, Asset, createdBeforeRestart));
        }

        [Fact]
        public void ReferenceIsBoundToOwnerAssetAndCurrentSettings()
        {
            var settings = Settings();
            var reference = DirectMediaReferences.Issue(settings, 42, Album, Asset);

            Assert.Throws<UnauthorizedAccessException>(() =>
                DirectMediaReferences.Validate(settings, Album, Guid.NewGuid(), reference));
            Assert.Throws<UnauthorizedAccessException>(() =>
                DirectMediaReferences.Validate(settings, Album, Asset, reference.Replace(".42.", ".43.")));

            settings.DirectAlbumIds = Guid.NewGuid().ToString("D");
            Assert.Throws<UnauthorizedAccessException>(() =>
                DirectMediaReferences.Validate(settings, Album, Asset, reference));
            settings.DirectAlbumIds = Album.ToString("D");
            settings.ApiKey = "rotated-secret";
            Assert.Throws<UnauthorizedAccessException>(() =>
                DirectMediaReferences.Validate(settings, Album, Asset, reference));
            settings.ApiKey = "server-secret";
            settings.EnableNativeDirect = false;
            Assert.Throws<UnauthorizedAccessException>(() =>
                DirectMediaReferences.Validate(settings, Album, Asset, reference));
        }

        [Fact]
        public void RouteIsAuthenticatedAndStrictlyLocalOnly()
        {
            var authentication = typeof(GetDirectMedia).GetCustomAttribute<AuthenticatedAttribute>();
            var route = typeof(GetDirectMedia).GetCustomAttribute<RouteAttribute>();
            Assert.NotNull(authentication);
            Assert.NotNull(route);
            Assert.True(route.Verbs.IndexOf("GET", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.True(route.Verbs.IndexOf("HEAD", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.NotNull(typeof(DirectMediaService).GetMethod("Head"));
            Assert.True(authentication.AllowLocalOnly);
            Assert.False(authentication.AllowLocal);
            Assert.False(authentication.AllowNullThrowIfInvalid);
        }

        [Fact]
        public void NativeImporterIsRetiredWhileAdministratorValidationRemainsAvailable()
        {
            Assert.Null(typeof(Plugin).Assembly.GetType("EmbyImmich.ImmichChannel"));
            Assert.NotNull(typeof(DirectCatalog).GetMethod("RequireAdministrator",
                BindingFlags.Static | BindingFlags.NonPublic));
        }

        [Theory]
        [InlineData("https://example.com")]
        [InlineData("http://127.0.0.1:8096/?token=secret")]
        [InlineData("http://user:pass@127.0.0.1:8096")]
        [InlineData("file:///C:/test")]
        public void LoopbackOverrideRejectsNonlocalOrAmbiguousUrls(string url)
        {
            Assert.Throws<ArgumentException>(() => EmbyLoopbackUrl.Validate(url));
        }

        [Fact]
        public void PhotoUsesTheExplicitRemotePrimaryImageInsteadOfItsMetadataAnchorPath()
        {
            const string handoff = "http://127.0.0.1:8096/custom/emby/EmbyImmich/Direct/" +
                "a1111111-1111-4111-8111-111111111111/b1111111-1111-4111-8111-111111111111?Reference=v1.example";
            var photo = new Photo
            {
                Path = @"C:\Emby\config\plugins\EmbyImmich\DirectCatalog\albums\anchor.json",
                ImageInfos = new[] { new ItemImageInfo { Path = handoff, Type = ImageType.Primary } }
            };

            Assert.Equal(handoff, photo.GetImageInfo(ImageType.Primary, 0).Path);
            Assert.NotEqual(handoff, photo.Path);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PublishedDirectLibraryMustRemainRegistered(bool registered)
        {
            var library = Stub<MediaBrowser.Controller.Library.ILibraryManager>.Create((method, arguments) =>
                method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo>
                {
                    new VirtualFolderInfo { Name = registered ? DirectCatalog.LibraryName : "Other library", ItemId = "direct-item" }
                } :
                throw new InvalidOperationException(method.Name));

            if (registered) DirectCatalog.RequirePublishedLibrary(library);
            else Assert.Throws<InvalidOperationException>(() => DirectCatalog.RequirePublishedLibrary(library));
        }

        [Fact]
        public void InitiatingOwnerMustStillBeAnActiveAdministrator()
        {
            var user = new User();
            var policy = new UserPolicy { IsAdministrator = true, EnableMediaPlayback = true };
            var users = Stub<MediaBrowser.Controller.Library.IUserManager>.Create((method, _) =>
                method.Name == "GetUserById" ? user :
                method.Name == "GetUserPolicy" ? policy :
                throw new InvalidOperationException(method.Name));

            DirectCatalog.RequireAdministrator(users, 42);
            policy.IsAdministrator = false;
            Assert.Throws<UnauthorizedAccessException>(() => DirectCatalog.RequireAdministrator(users, 42));
            policy.IsAdministrator = true;
            policy.IsDisabled = true;
            Assert.Throws<UnauthorizedAccessException>(() => DirectCatalog.RequireAdministrator(users, 42));
        }

        [Theory]
        [InlineData("127.0.0.1", true, true)]
        [InlineData("::1", true, true)]
        [InlineData("::ffff:127.0.0.1", true, true)]
        [InlineData("127.0.0.1", false, false)]
        [InlineData("192.168.1.5", true, false)]
        [InlineData(null, true, false)]
        public void HandoffRequiresAnActualLoopbackSocket(string ip, bool local, bool expected)
        {
            var request = Stub<MediaBrowser.Model.Services.IRequest>.Create((method, _) =>
                method.Name == "get_RemoteIp" ? ip == null ? null : IPAddress.Parse(ip) :
                method.Name == "get_IsSocketConnectionLocal" ? (object)local :
                throw new InvalidOperationException(method.Name));
            Assert.Equal(expected, DirectMediaService.IsLoopbackTransport(request));
        }

        [Fact]
        public async Task ExplicitLoopbackPathIsPreservedWithoutAddingAnEmbySuffix()
        {
            var settings = Settings();
            var host = Stub<IServerApplicationHost>.Create((method, _) =>
                throw new InvalidOperationException("The explicit URL should be used."));
            var baseUrl = await DirectMediaReferences.GetLoopbackBaseUrlAsync(settings, host, CancellationToken.None);
            var url = DirectMediaReferences.GetMediaUrl(baseUrl, Album, Asset, ".jpg",
                DirectMediaReferences.Issue(settings, 42, Album, Asset));

            Assert.StartsWith("http://127.0.0.1:8096/custom/emby/EmbyImmich/Direct/" +
                Album.ToString("D") + "/" + Asset.ToString("D") + "/" + Asset.ToString("D") + ".jpg?", url);
            Assert.Equal(-1, url.IndexOf("/emby/emby/", StringComparison.OrdinalIgnoreCase));
            Assert.True(DirectMediaReferences.IsMediaUrlFor(url, Album, Asset, ".jpg"));
            Assert.False(DirectMediaReferences.IsMediaUrlFor(url, Album, Guid.NewGuid(), ".jpg"));
            Assert.False(DirectMediaReferences.IsMediaUrlFor(url.Replace("127.0.0.1", "emby.example"),
                Album, Asset, ".jpg"));
        }

        [Fact]
        public async Task EmptyEmbyUrlUsesServerHostLoopbackUrl()
        {
            var settings = Settings();
            settings.EmbyPublicUrl = null;
            var host = Stub<IServerApplicationHost>.Create((method, _) =>
                method.Name == "GetLocalApiUrl" ? "http://localhost:8096/custom" :
                throw new InvalidOperationException(method.Name));

            var baseUrl = await DirectMediaReferences.GetLoopbackBaseUrlAsync(settings, host, CancellationToken.None);
            Assert.Equal("http://localhost:8096/custom", baseUrl.AbsoluteUri.TrimEnd('/'));
        }

        [Theory]
        [InlineData("http://192.168.1.20:8096")]
        [InlineData("https://user:pass@localhost:8096")]
        [InlineData("http://localhost:8096/?api_key=secret")]
        public async Task ExplicitUrlMustBeAPlainLoopbackOrigin(string embyUrl)
        {
            var settings = Settings();
            settings.EmbyPublicUrl = embyUrl;
            var host = Stub<IServerApplicationHost>.Create((method, _) =>
                throw new InvalidOperationException("The explicit URL should be validated."));

            await Assert.ThrowsAsync<ArgumentException>(() =>
                DirectMediaReferences.GetLoopbackBaseUrlAsync(settings, host, CancellationToken.None));
        }

        [Fact]
        public void CatalogUsesOnlyPluginConfigurationPath()
        {
            var configurationPath = Path.Combine(Path.GetTempPath(), "Emby", "config", "plugins");
            var paths = Stub<IApplicationPaths>.Create((method, _) =>
                method.Name == "get_PluginConfigurationsPath" ? configurationPath :
                throw new InvalidOperationException(method.Name));

            Assert.Equal(Path.Combine(configurationPath, "EmbyImmich", "DirectCatalog"),
                DirectCatalog.GetRoot(paths));
        }
    }
}
