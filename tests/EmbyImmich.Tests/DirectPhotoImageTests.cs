using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Users;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class DirectPhotoImageTests
    {
        [Theory]
        [InlineData("valid")]
        [InlineData("json")]
        [InlineData("oversized")]
        [InlineData("chunked-oversized")]
        [InlineData("wrong-length")]
        [InlineData("http-error")]
        public async Task PreviewReadsUseThumbnailEndpointAndRejectInvalidOrUnboundedContent(string mode)
        {
            var asset = Guid.NewGuid();
            var calls = 0;
            using (var client = new ImmichClient(new Uri("https://immich.example"), "secret", false, new Handler(request =>
            {
                calls++;
                Assert.Equal("/api/assets/" + asset + "/thumbnail", request.RequestUri.AbsolutePath);
                Assert.Equal("?size=preview", request.RequestUri.Query);
                Assert.Equal(HttpMethod.Get, request.Method);
                var response = new HttpResponseMessage(mode == "http-error" ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
                {
                    Content = mode == "chunked-oversized" ?
                        new StreamContent(new NonSeekableMemoryStream(new byte[16 * 1024 * 1024 + 1])) :
                        new ByteArrayContent(mode == "json" ? new byte[] { 123, 125 } : new byte[] { 255, 216, 255, 217 })
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                if (mode == "oversized") response.Content.Headers.ContentLength = 16 * 1024 * 1024 + 1;
                if (mode == "wrong-length") response.Content.Headers.ContentLength = 5;
                return response;
            })))
            {
                if (mode == "valid")
                {
                    var preview = await client.GetPreviewImageAsync(asset, CancellationToken.None);
                    using (preview.Stream)
                    {
                        Assert.Equal(ImageFormat.Jpg, preview.Format);
                        Assert.Equal(0, preview.Stream.Position);
                        Assert.Equal(4, preview.Stream.Length);
                    }
                }
                else if (mode == "http-error")
                    await Assert.ThrowsAsync<HttpRequestException>(() => client.GetPreviewImageAsync(asset, CancellationToken.None));
                else await Assert.ThrowsAsync<InvalidDataException>(() => client.GetPreviewImageAsync(asset, CancellationToken.None));
            }
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task PhotoProviderRechecksMembershipAndSettingsWithoutCopyingAnOriginal()
        {
            var album = Guid.NewGuid();
            var asset = Guid.NewGuid();
            var root = Path.Combine(Environment.CurrentDirectory, "preview-catalog");
            var folder = new Folder { InternalId = 10, Path = Path.Combine(root, album.ToString()) };
            var settings = new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret",
                EnableNativeDirect = true, DirectAlbumIds = album.ToString() };
            var photo = new Photo { ParentId = 10, Path = DirectMediaReferences.GetMediaUrl(new Uri("http://localhost:8096"),
                album, asset, ".jpg", DirectMediaReferences.Issue(settings, 42, album, asset)) };
            var policy = new UserPolicy { IsAdministrator = true, EnableMediaPlayback = true };
            var users = Stub<IUserManager>.Create((method, _) => method.Name == "GetUserById" ? new User() :
                method.Name == "GetUserPolicy" ? policy : method.Name == "GetUserList" ? Array.Empty<User>() :
                throw new InvalidOperationException(method.Name));
            var library = Stub<ILibraryManager>.Create((method, _) => method.Name == "GetItemById" ? folder :
                method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo>
                { new VirtualFolderInfo { Name = DirectCatalog.LibraryName, ItemId = "10", Locations = new[] { root } } } :
                throw new InvalidOperationException(method.Name));
            var member = true;
            var previews = 0;
            var provider = new DirectPhotoImageProvider(library, users, root, () => settings, _ =>
                new ImmichClient(new Uri(settings.ServerUrl), settings.ApiKey, false, new Handler(request =>
                {
                    if (request.RequestUri.AbsolutePath == "/api/albums")
                        return Json("[{\"id\":\"" + album + "\",\"albumName\":\"Holiday\",\"assetCount\":" + (member ? 1 : 0) + "}]");
                    if (request.RequestUri.AbsolutePath == "/api/albums/" + album)
                        return Json("{\"id\":\"" + album + "\",\"assetCount\":" + (member ? 1 : 0) + ",\"assets\":[" +
                            (member ? "{\"id\":\"" + asset + "\",\"type\":\"IMAGE\",\"originalFileName\":\"image.jpg\"}" : "") + "]}");
                    Assert.EndsWith("/thumbnail", request.RequestUri.AbsolutePath);
                    previews++;
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 255, 216, 255, 217 }) };
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    return response;
                })));
            Assert.True(provider.Supports(photo));
            var image = await provider.ReadAsync(photo, ImageType.Primary, CancellationToken.None);
            image.Stream.Dispose();
            Assert.Equal(1, previews);
            member = false;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.ReadAsync(photo, ImageType.Primary, CancellationToken.None));
            settings.ApiKey = "rotated";
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.ReadAsync(photo, ImageType.Primary, CancellationToken.None));
            Assert.Equal(1, previews);
        }

        private static HttpResponseMessage Json(string body) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        private sealed class NonSeekableMemoryStream : MemoryStream
        {
            internal NonSeekableMemoryStream(byte[] bytes) : base(bytes) { }
            public override bool CanSeek => false;
        }
        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> response;
            internal Handler(Func<HttpRequestMessage, HttpResponseMessage> response) => this.response = response;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
                Task.FromResult(response(request));
        }
    }
}
