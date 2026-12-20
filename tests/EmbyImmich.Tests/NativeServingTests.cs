using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Users;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class NativeServingTests
    {
        private static readonly Guid Album = Guid.Parse("a1111111-1111-4111-8111-111111111111");
        private static readonly Guid Photo = Guid.Parse("b1111111-1111-4111-8111-111111111111");
        private static readonly Guid Video = Guid.Parse("c1111111-1111-4111-8111-111111111111");
        private static ImmichConfiguration Settings() => new ImmichConfiguration
        {
            ServerUrl = "https://immich.example", ApiKey = "secret", DirectAlbumIds = Album.ToString(),
            EnableNativeDirect = true, EmbyPublicUrl = "http://127.0.0.1:8096/emby"
        };

        [Fact]
        public void TicketsAreScopedExpiringAndRevokedWhenSettingsChange()
        {
            var settings = Settings();
            var now = DateTimeOffset.UtcNow;
            var ticket = NativeMediaTickets.Issue(settings, 42, Album, Photo, now);
            Assert.DoesNotContain("secret", ticket);
            Assert.Equal(42, NativeMediaTickets.Validate(settings, Album, Photo, ticket, now));
            Assert.Throws<UnauthorizedAccessException>(() => NativeMediaTickets.Validate(settings, Album, Video, ticket, now));
            Assert.Throws<UnauthorizedAccessException>(() => NativeMediaTickets.Validate(settings, Album, Photo, ticket + "x", now));
            Assert.Throws<UnauthorizedAccessException>(() => NativeMediaTickets.Validate(settings, Album, Photo, ticket, now.AddMinutes(31)));
            settings.ApiKey = "changed";
            Assert.Throws<UnauthorizedAccessException>(() => NativeMediaTickets.Validate(settings, Album, Photo, ticket, now));
            settings = Settings();
            settings.EnableNativeDirect = false;
            Assert.Throws<UnauthorizedAccessException>(() => NativeMediaTickets.RequireAlbum(settings, Album));
            Assert.Throws<UnauthorizedAccessException>(() => NativeMediaTickets.Validate(settings, Album, Photo, ticket, now));
        }

        [Fact]
        public void RemoteRequestsRequireAnAuthenticatedMatchingOwner()
        {
            NativeMediaService.RequireRemoteOwner(42, 42);
            Assert.Throws<UnauthorizedAccessException>(() => NativeMediaService.RequireRemoteOwner(42, 0));
            Assert.Throws<UnauthorizedAccessException>(() => NativeMediaService.RequireRemoteOwner(42, 43));
        }

        [Fact]
        public void NativeRouteAllowsLocalServerFetchesWithoutAnonymousRemoteAccess()
        {
            var authentication = typeof(GetNativeMedia).GetCustomAttribute<AuthenticatedAttribute>();
            Assert.NotNull(authentication);
            Assert.True(authentication.AllowLocal);
            Assert.False(authentication.AllowNullThrowIfInvalid);
            Assert.False(authentication.AllowBeforeStartupWizard);
        }

        [Theory]
        [InlineData("127.0.0.1", true, true)]
        [InlineData("::1", true, true)]
        [InlineData("::ffff:127.0.0.1", true, true)]
        [InlineData("127.0.0.1", false, false)]
        [InlineData("192.168.1.10", true, false)]
        [InlineData(null, true, false)]
        public void OnlyRealLoopbackSocketsUseTheServerTransport(string ip, bool localSocket, bool expected)
        {
            var request = Stub<IRequest>.Create((method, _) =>
                method.Name == "get_RemoteIp" ? ip == null ? null : IPAddress.Parse(ip) :
                method.Name == "get_IsSocketConnectionLocal" ? (object)localSocket :
                throw new InvalidOperationException(method.Name));
            Assert.Equal(expected, NativeMediaService.IsLoopbackTransport(request));
        }

        [Theory]
        [InlineData("photo.HEIC", "image/heic")]
        [InlineData("photo.heif", "image/heif")]
        public void NativeHeifPhotosCanReachEmbysImageDecoder(string name, string expected)
        {
            Assert.Equal(expected, NativeMediaService.ContentType(new ImmichAsset { Type = "IMAGE", OriginalFileName = name }));
            Assert.Throws<InvalidDataException>(() =>
                NativeMediaService.ContentType(new ImmichAsset { Type = "VIDEO", OriginalFileName = name }));
        }

        [Theory]
        [InlineData("https://user:pass@emby.example")]
        [InlineData("https://emby.example/?token=secret")]
        [InlineData("file:///C:/private")]
        [InlineData("https://external.example")]
        public void RejectsUnsafeEmbyUrls(string url) =>
            Assert.Throws<ArgumentException>(() => NativeMediaTickets.ValidateBaseUrl(url));

        [Theory]
        [InlineData("http://127.0.0.1:8096/emby")]
        [InlineData("http://127.0.0.1:8096")]
        public async Task NativeChannelKeepsPhotosAndVideosInSameAlbumWithoutImmichCredentials(string embyUrl)
        {
            var settings = Settings();
            settings.EmbyPublicUrl = embyUrl;
            var users = AdminUsers();
            var channel = new ImmichChannel(users, EmptyLibrary(), () => settings, _ => Client(request =>
            {
                if (request.RequestUri.AbsolutePath == "/api/albums")
                    return Json("[{\"id\":\"" + Album + "\",\"albumName\":\"Holiday\",\"assetCount\":2}]");
                return Json("{\"id\":\"" + Album + "\",\"assetCount\":2,\"assets\":[" +
                    "{\"id\":\"" + Photo + "\",\"type\":\"IMAGE\",\"originalFileName\":\"image.jpg\"}," +
                    "{\"id\":\"" + Video + "\",\"type\":\"VIDEO\",\"originalFileName\":\"video.mp4\"}]}");
            }));
            var root = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = 42 }, CancellationToken.None);
            Assert.Equal(Album.ToString(), Assert.Single(root.Items).Id);
            Assert.Equal(ChannelFolderType.Container, root.Items[0].FolderType);
            var album = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = 42, FolderId = Album.ToString() }, CancellationToken.None);
            Assert.Equal(2, album.Items.Count);
            Assert.Equal(ChannelMediaType.Photo, album.Items[0].MediaType);
            Assert.Equal(ChannelMediaType.Video, album.Items[1].MediaType);
            Assert.All(album.Items, item =>
            {
                var source = Assert.Single(item.MediaSources);
                Assert.StartsWith(embyUrl.TrimEnd('/') + "/EmbyImmich/Native/", source.Path);
                Assert.DoesNotContain("secret", source.Path);
                Assert.DoesNotContain("immich.example", source.Path);
                Assert.Empty(source.RequiredHttpHeaders);
                Assert.False(source.SupportsDirectPlay);
            });
        }

        [Fact]
        public void NativeAccessRequiresNonAdminChannelRestrictions()
        {
            var policy = new UserPolicy { IsAdministrator = false, EnableAllChannels = true };
            Assert.Throws<UnauthorizedAccessException>(() => NativeAccess.RequireRestrictedPolicy(policy, new[] { "native-id" }));
            policy.EnableAllChannels = false;
            policy.EnabledChannels = new[] { "native-id" };
            Assert.Throws<UnauthorizedAccessException>(() => NativeAccess.RequireRestrictedPolicy(policy, new[] { "native-id" }));
            policy.EnabledChannels = new[] { "tunein-id" };
            NativeAccess.RequireRestrictedPolicy(policy, new[] { "native-id" });
            Assert.Throws<UnauthorizedAccessException>(() => NativeAccess.RequireRestrictedPolicy(policy, Array.Empty<string>()));
            policy.EnabledChannels = Array.Empty<string>();
            NativeAccess.RequireRestrictedPolicy(policy, Array.Empty<string>());
        }

        [Fact]
        public async Task NativeChannelRejectsAnonymousAndNonAdminUsersBeforeNetworkAccess()
        {
            var policy = new UserPolicy { IsAdministrator = false, EnableMediaPlayback = true };
            var users = Stub<IUserManager>.Create((method, arguments) =>
                method.Name == "GetUserById" ? new User() : method.Name == "GetUserPolicy" ? policy :
                throw new InvalidOperationException(method.Name));
            var channel = new ImmichChannel(users, EmptyLibrary(), Settings, _ => throw new InvalidOperationException("Must not contact Immich"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                channel.GetChannelItems(new InternalChannelItemQuery { UserId = 0 }, CancellationToken.None));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                channel.GetChannelItems(new InternalChannelItemQuery { UserId = 42 }, CancellationToken.None));
            policy.IsAdministrator = true;
            policy.IsDisabled = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                channel.GetChannelItems(new InternalChannelItemQuery { UserId = 42 }, CancellationToken.None));
        }

        [Fact]
        public async Task NativeChannelRejectsUnselectedAlbum()
        {
            var channel = new ImmichChannel(AdminUsers(), EmptyLibrary(), Settings, _ => Client(_ => throw new InvalidOperationException("Must not send a request")));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                channel.GetChannelItems(new InternalChannelItemQuery { UserId = 42, FolderId = Video.ToString() }, CancellationToken.None));
        }
        [Fact]
        public async Task ServerImporterUsesOnlyTheExplicitAdministratorRefreshScope()
        {
            var settings = Settings();
            var channel = new ImmichChannel(AdminUsers(), EmptyLibrary(), () => settings, _ => Client(request =>
                request.RequestUri.AbsolutePath == "/api/albums" ?
                    Json("[{\"id\":\"" + Album + "\",\"albumName\":\"Holiday\",\"assetCount\":0}]") :
                    Json("{\"id\":\"" + Album + "\",\"assetCount\":0,\"assets\":[]}")));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                channel.GetChannelItems(new InternalChannelItemQuery { UserId = 0 }, CancellationToken.None));
            using (var scope = NativeRefreshContext.Enter(42))
            {
                var root = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = 0 }, CancellationToken.None);
                Assert.Single(root.Items);
                await channel.GetChannelItems(new InternalChannelItemQuery { UserId = 0, FolderId = Album.ToString() }, CancellationToken.None);
                Assert.Contains(Album, scope.AlbumsRead.Keys);
            }
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                channel.GetChannelItems(new InternalChannelItemQuery { UserId = 0 }, CancellationToken.None));
        }

        [Fact]
        public async Task NativeChannelRefusesNetworkWhenNonAdminHasAllChannelsEnabled()
        {
            var admin = new User { InternalId = 42 };
            var viewer = new User { InternalId = 43 };
            var users = Stub<IUserManager>.Create((method, arguments) =>
                method.Name == "GetUserById" ? admin : method.Name == "GetUserList" ? new[] { admin, viewer } :
                method.Name == "GetUserPolicy" ? ((User)arguments[0]).InternalId == 42 ?
                    new UserPolicy { IsAdministrator = true, EnableMediaPlayback = true } :
                    new UserPolicy { EnableAllChannels = true } : throw new InvalidOperationException(method.Name));
            var channel = new ImmichChannel(users, EmptyLibrary(), Settings, _ => throw new InvalidOperationException("Must not create a client"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                channel.GetChannelItems(new InternalChannelItemQuery { UserId = 42 }, CancellationToken.None));
        }

        [Fact]
        public async Task OriginalRangeIsStreamedWithExactOffsetsAndTotalLength()
        {
            using (var client = Client(request =>
            {
                Assert.Equal("bytes=2-4", request.Headers.Range.ToString());
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[] { 2, 3, 4 }) };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 4, 10);
                return response;
            }))
            using (var media = await client.OpenOriginalRangeAsync(Photo, 2, 3, 10, CancellationToken.None))
            using (var output = new MemoryStream())
            {
                await media.Stream.CopyToAsync(output);
                Assert.Equal(new byte[] { 2, 3, 4 }, output.ToArray());
                Assert.Equal(3, media.Length);
                Assert.Equal(10, media.TotalLength);
            }
        }

        [Fact]
        public async Task RejectsServerIgnoringSeekAndMismatchedRange()
        {
            using (var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[10]) }))
                await Assert.ThrowsAsync<HttpRequestException>(() => client.OpenOriginalRangeAsync(Photo, 2, 3, 10, CancellationToken.None));
            using (var client = Client(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[3]) };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 2, 10);
                return response;
            }))
                await Assert.ThrowsAsync<InvalidDataException>(() => client.OpenOriginalRangeAsync(Photo, 2, 3, 10, CancellationToken.None));
        }

        [Fact]
        public async Task ProbeUsesTotalOriginalLengthNotRangeLength()
        {
            using (var client = Client(request =>
            {
                Assert.Equal("bytes=0-0", request.Headers.Range.ToString());
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[1]) };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 100000000);
                return response;
            }))
                Assert.Equal(100000000, await client.GetOriginalLengthAsync(Photo, CancellationToken.None));
        }

        private static IUserManager AdminUsers() => Stub<IUserManager>.Create((method, arguments) =>
            method.Name == "GetUserById" ? new User() : method.Name == "GetUserPolicy" ?
                new UserPolicy { IsAdministrator = true, EnableMediaPlayback = true } :
                method.Name == "GetUserList" ? Array.Empty<User>() : throw new InvalidOperationException(method.Name));
        private static ILibraryManager EmptyLibrary() => Stub<ILibraryManager>.Create((method, arguments) =>
            method.Name == "GetItemList" ? Array.Empty<BaseItem>() : throw new InvalidOperationException(method.Name));
        private static ImmichClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
            new ImmichClient(new Uri("https://immich.example"), "secret", false, new Handler(respond));
        private static HttpResponseMessage Json(string value) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value) };
        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> respond;
            public Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) => this.respond = respond;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Assert.Equal("secret", Assert.Single(request.Headers.GetValues("x-api-key")));
                return Task.FromResult(respond(request));
            }
        }
    }

    public class Stub<T> : DispatchProxy where T : class
    {
        public Func<MethodInfo, object[], object> Respond { get; set; }
        public static T Create(Func<MethodInfo, object[], object> respond)
        {
            var value = Create<T, Stub<T>>();
            ((Stub<T>)(object)value).Respond = respond;
            return value;
        }
        protected override object Invoke(MethodInfo method, object[] arguments) => Respond(method, arguments);
    }
}
