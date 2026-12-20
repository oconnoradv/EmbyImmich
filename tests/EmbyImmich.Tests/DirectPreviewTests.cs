using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class DirectPreviewTests
    {
        private static readonly Guid Album = Guid.Parse("a1111111-1111-4111-8111-111111111111");
        private static readonly Guid OtherAlbum = Guid.Parse("a2222222-2222-4222-8222-222222222222");
        private static readonly Guid Asset = Guid.Parse("b1111111-1111-4111-8111-111111111111");

        [Fact]
        public async Task SelectedAlbumAndMemberAssetAreReadOnlyPreviewed()
        {
            var downloads = 0;
            using (var client = Client(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                if (request.RequestUri.AbsolutePath == "/api/albums") return Json(Albums());
                if (request.RequestUri.AbsolutePath == "/api/albums/" + Album) return Json(Details("image.jpg", "IMAGE"));
                Assert.Equal("/api/assets/" + Asset + "/original", request.RequestUri.AbsolutePath);
                downloads++;
                return Bytes("image");
            }))
            {
                var media = await new DirectPreview(client, Album.ToString()).GetMediaAsync(Album, Asset, CancellationToken.None);
                Assert.Equal("image/jpeg", media.ContentType);
                Assert.Equal("image", Encoding.UTF8.GetString(media.Bytes));
                Assert.Equal(1, downloads);
            }
        }

        [Fact]
        public async Task RejectsUnselectedAlbumBeforeAnyRequests()
        {
            using (var client = Client(_ => throw new InvalidOperationException("Unexpected request")))
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    new DirectPreview(client, Album.ToString()).GetAssetsAsync(OtherAlbum, CancellationToken.None));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    new DirectPreview(client, null).GetAssetsAsync(Album, CancellationToken.None));
            }
        }

        [Fact]
        public async Task RejectsAssetOutsideSelectedAlbum()
        {
            using (var client = Client(request => request.RequestUri.AbsolutePath == "/api/albums"
                ? Json(Albums()) : Json(Details("image.jpg", "IMAGE"))))
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    new DirectPreview(client, Album.ToString()).GetMediaAsync(Album, OtherAlbum, CancellationToken.None));
        }

        [Fact]
        public async Task RejectsUnsupportedFormatsBeforeDownloading()
        {
            using (var client = Client(request => request.RequestUri.AbsolutePath == "/api/albums"
                ? Json(Albums()) : Json(Details("untrusted.svg", "IMAGE"))))
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    new DirectPreview(client, Album.ToString()).GetMediaAsync(Album, Asset, CancellationToken.None));
        }

        [Fact]
        public async Task RejectsOversizedMedia()
        {
            using (var client = Client(request =>
            {
                if (request.RequestUri.AbsolutePath == "/api/albums") return Json(Albums());
                if (request.RequestUri.AbsolutePath == "/api/albums/" + Album) return Json(Details("video.mp4", "VIDEO"));
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(new byte[DirectPreview.MaximumBytes + 1]) };
            }))
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    new DirectPreview(client, Album.ToString()).GetMediaAsync(Album, Asset, CancellationToken.None));
        }

        [Fact]
        public async Task RejectsOversizedMediaWithoutContentLength()
        {
            using (var client = Client(request =>
            {
                if (request.RequestUri.AbsolutePath == "/api/albums") return Json(Albums());
                if (request.RequestUri.AbsolutePath == "/api/albums/" + Album) return Json(Details("video.mp4", "VIDEO"));
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StreamContent(new UnknownLengthStream(DirectPreview.MaximumBytes + 1)) };
            }))
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    new DirectPreview(client, Album.ToString()).GetMediaAsync(Album, Asset, CancellationToken.None));
        }

        [Fact]
        public void PreviewEndpointsAreRestrictedToAdministrators()
        {
            foreach (var type in new[] { typeof(GetPreviewAssets), typeof(GetPreviewMedia) })
                Assert.Equal("Admin", type.GetCustomAttribute<AuthenticatedAttribute>()?.Roles);
        }

        private static string Albums() => "[{\"id\":\"" + Album + "\",\"albumName\":\"album\",\"assetCount\":1}]";
        private static string Details(string name, string type) =>
            "{\"id\":\"" + Album + "\",\"assetCount\":1,\"assets\":[{\"id\":\"" + Asset +
            "\",\"type\":\"" + type + "\",\"originalFileName\":\"" + name + "\"}]}";
        private static ImmichClient Client(Func<HttpRequestMessage, HttpResponseMessage> response) =>
            new ImmichClient(new Uri("https://immich.example"), "secret", false, new FakeHandler(response));
        private static HttpResponseMessage Json(string body) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Bytes(string body) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> response;
            internal FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> response) => this.response = response;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(response(request));
            }
        }

        private sealed class UnknownLengthStream : Stream
        {
            private int remaining;
            internal UnknownLengthStream(int length) => remaining = length;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count)
            {
                var size = Math.Min(remaining, count);
                Array.Clear(buffer, offset, size);
                remaining -= size;
                return size;
            }
            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
