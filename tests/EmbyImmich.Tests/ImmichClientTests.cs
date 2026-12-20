using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class ImmichClientTests
    {
        private const string AlbumId = "fae1179a-12f3-4f07-8599-cb082decc3b3";
        private const string Album = "{\"id\":\"" + AlbumId + "\",\"albumName\":\"Holidays\",\"assetCount\":3,\"albumThumbnailAssetId\":null}";

        [Theory]
        [InlineData(HttpStatusCode.OK)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task DirectPhotoPermissionCheckRequiresPreviewAccessAfterSuccessfulReadAndDownload(HttpStatusCode previewStatus)
        {
            var assetId = Guid.Parse(AlbumId);
            var calls = 0;
            using (var client = Client(request =>
            {
                calls++;
                if (request.RequestUri.AbsolutePath.EndsWith("/original"))
                    return new HttpResponseMessage(HttpStatusCode.PartialContent);
                if (request.RequestUri.AbsolutePath.EndsWith("/thumbnail"))
                {
                    Assert.Equal("?size=preview", request.RequestUri.Query);
                    var response = new HttpResponseMessage(previewStatus)
                    { Content = new ByteArrayContent(new byte[] { 255, 216, 255, 217 }) };
                    response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                    return response;
                }
                return Json("{\"id\":\"" + assetId + "\"}");
            }))
            {
                if (previewStatus == HttpStatusCode.OK)
                    await client.CheckAssetReadAndDownloadAsync(assetId, CancellationToken.None, true);
                else
                {
                    var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                        client.CheckAssetReadAndDownloadAsync(assetId, CancellationToken.None, true));
                    Assert.Contains("HTTP 403", error.Message);
                    Assert.Contains("asset.view", error.Message);
                    Assert.DoesNotContain("secret", error.Message);
                    Assert.Equal("ApiKey", OperationErrors.SetupField(error));
                }
            }
            Assert.Equal(3, calls);
        }

        [Fact]
        public async Task AlbumListingUsesOnlyAuthenticatedGetAndKeepsServerPath()
        {
            var handler = new FakeHandler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("https://immich.example/subpath/api/albums", request.RequestUri.ToString());
                Assert.Equal("secret", Assert.Single(request.Headers.GetValues("x-api-key")));
                return Json("[" + Album + "]");
            });
            using (var client = new ImmichClient(new Uri("https://immich.example/subpath"), "secret", false, handler))
            {
                var albums = await client.GetAlbumsAsync(CancellationToken.None);
                Assert.Equal(Guid.Parse(AlbumId), Assert.Single(albums).Id);
                Assert.Equal(3, albums[0].AssetCount);
            }
        }

        [Fact]
        public async Task ReadsAllPagesFromReadOnlySearchWhenAlbumDetailsDoNotIncludeAssets()
        {
            var album = Guid.Parse(AlbumId);
            var image = Guid.Parse("b1111111-1111-4111-8111-111111111111");
            var video = Guid.Parse("c1111111-1111-4111-8111-111111111111");
            var calls = 0;
            using (var client = Client(request =>
            {
                if (request.Method == HttpMethod.Get)
                    return Json("{\"id\":\"" + album + "\",\"assetCount\":2}");
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("/api/search/metadata", request.RequestUri.AbsolutePath);
                var body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains("\"albumIds\":[\"" + album + "\"]", body);
                calls++;
                return calls == 1
                    ? Json("{\"assets\":{\"items\":[{\"id\":\"" + image + "\",\"type\":\"IMAGE\",\"originalFileName\":\"a.jpg\"}],\"nextPage\":\"2\"}}")
                    : Json("{\"assets\":{\"items\":[{\"id\":\"" + video + "\",\"type\":\"VIDEO\",\"originalFileName\":\"b.mp4\"}],\"nextPage\":null}}");
            }))
            {
                var assets = await client.GetAlbumAssetsAsync(new ImmichAlbum(album, "Album", 2, null), CancellationToken.None);
                Assert.Equal(2, assets.Count);
                Assert.Equal(image, assets[0].Id);
                Assert.Equal(video, assets[1].Id);
                Assert.Equal(2, calls);
            }
        }

        [Theory]
        [InlineData(HttpStatusCode.OK)]
        [InlineData(HttpStatusCode.PartialContent)]
        public async Task PermissionCheckRequestsAssetAndOriginalHeaders(HttpStatusCode downloadStatus)
        {
            var assetId = Guid.Parse(AlbumId);
            var calls = 0;
            using (var client = Client(request =>
            {
                calls++;
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("secret", Assert.Single(request.Headers.GetValues("x-api-key")));
                if (calls == 1)
                {
                    Assert.Equal("/api/assets/" + assetId, request.RequestUri.AbsolutePath);
                    return Json("{\"id\":\"" + assetId + "\"}");
                }
                Assert.Equal("/api/assets/" + assetId + "/original", request.RequestUri.AbsolutePath);
                Assert.Equal("bytes=0-0", request.Headers.Range.ToString());
                return new HttpResponseMessage(downloadStatus);
            }))
                await client.CheckAssetReadAndDownloadAsync(assetId, CancellationToken.None);
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task PermissionCheckFailsOnForbiddenDownloadWithoutExposingKey()
        {
            var assetId = Guid.Parse(AlbumId);
            using (var client = Client(request => request.RequestUri.AbsolutePath.EndsWith("/original")
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : Json("{\"id\":\"" + assetId + "\"}")))
            {
                var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                    client.CheckAssetReadAndDownloadAsync(assetId, CancellationToken.None));
                Assert.Contains("403", error.Message);
                Assert.DoesNotContain("secret", error.Message);
            }
        }

        [Fact]
        public async Task PermissionCheckRejectsWrongAssetBeforeDownload()
        {
            var calls = 0;
            using (var client = Client(_ => { calls++; return Json("{\"id\":\"00000000-0000-0000-0000-000000000001\"}"); }))
                await Assert.ThrowsAsync<System.IO.InvalidDataException>(() =>
                    client.CheckAssetReadAndDownloadAsync(Guid.Parse(AlbumId), CancellationToken.None));
            Assert.Equal(1, calls);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("[{}]")]
        [InlineData("[{\"id\":\"bad\",\"albumName\":\"x\",\"assetCount\":0}]")]
        [InlineData("[{\"id\":\"fae1179a-12f3-4f07-8599-cb082decc3b3\",\"albumName\":\"x\",\"assetCount\":\"0\"}]")]
        public async Task RejectsInvalidResponses(string body)
        {
            using (var client = Client(_ => Json(body)))
                await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => client.GetAlbumsAsync(CancellationToken.None));
        }

        [Fact]
        public async Task RejectsDuplicateIds()
        {
            using (var client = Client(_ => Json("[" + Album + "," + Album + "]")))
                await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => client.GetAlbumsAsync(CancellationToken.None));
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Redirect)]
        [InlineData(HttpStatusCode.InternalServerError)]
        public async Task ReportsFailureWithoutLeakingCredentials(HttpStatusCode status)
        {
            using (var client = Client(_ => new HttpResponseMessage(status)))
            {
                var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAlbumsAsync(CancellationToken.None));
                Assert.DoesNotContain("secret", error.Message);
                Assert.Contains(((int)status).ToString(), error.Message);
            }
        }

        [Fact]
        public async Task HonorsCancellation()
        {
            using (var client = Client(_ => Json("[]")))
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAlbumsAsync(cancellation.Token));
            }
        }

        [Fact]
        public async Task RejectsOversizedResponse()
        {
            using (var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[16 * 1024 * 1024 + 1])
            }))
                await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => client.GetAlbumsAsync(CancellationToken.None));
        }

        [Fact]
        public async Task ProductionHandlerDoesNotFollowRedirects()
        {
            var source = new TcpListener(IPAddress.Loopback, 0);
            var destination = new TcpListener(IPAddress.Loopback, 0);
            source.Start();
            destination.Start();
            try
            {
                var sourcePort = ((IPEndPoint)source.LocalEndpoint).Port;
                var destinationPort = ((IPEndPoint)destination.LocalEndpoint).Port;
                using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var client = new ImmichClient(new Uri("http://127.0.0.1:" + sourcePort), "secret", true))
                {
                    var request = client.GetAlbumsAsync(cancellation.Token);
                    using (var socket = await source.AcceptTcpClientAsync(cancellation.Token))
                    using (var stream = socket.GetStream())
                    {
                        var buffer = new byte[4096];
                        await stream.ReadAsync(buffer, cancellation.Token);
                        var redirect = Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:" +
                            destinationPort + "/stolen\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(redirect, cancellation.Token);
                    }
                    var error = await Assert.ThrowsAsync<HttpRequestException>(() => request);
                    Assert.Contains("302", error.Message);
                    Assert.False(destination.Pending());
                }
            }
            finally
            {
                source.Stop();
                destination.Stop();
            }
        }

        [Fact]
        public void RejectsUnsafeServerUrls()
        {
            Assert.Throws<ArgumentException>(() => ClientFor("http://example.test", false));
            Assert.Throws<ArgumentException>(() => ClientFor("https://user:pass@example.test", false));
            Assert.Throws<ArgumentException>(() => ClientFor("https://example.test/?token=secret", false));
            using (ClientFor("http://example.test", true)) { }
        }

        private static ImmichClient ClientFor(string url, bool allowHttp) =>
            new ImmichClient(new Uri(url), "secret", allowHttp, new FakeHandler(_ => Json("[]")));
        private static ImmichClient Client(Func<HttpRequestMessage, HttpResponseMessage> response) =>
            new ImmichClient(new Uri("https://immich.example"), "secret", false, new FakeHandler(response));
        private static HttpResponseMessage Json(string body) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> response;
            public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> response) => this.response = response;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(response(request));
            }
        }
    }
}
