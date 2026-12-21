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
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Users;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class DirectMediaServingTests
    {
        [Theory]
        [InlineData("GET", ".mp4", "video/mp4")]
        [InlineData("HEAD", ".mp4", "video/mp4")]
        [InlineData("GET", ".AVI", "video/x-msvideo")]
        [InlineData("HEAD", ".avi", "video/x-msvideo")]
        public async Task HandoffPreservesHeadAndOriginalRangesAndRechecksMembership(string verb, string extension, string contentType)
        {
            var album = Guid.NewGuid();
            var asset = Guid.NewGuid();
            var selected = true;
            var settings = new ImmichConfiguration
            {
                ServerUrl = "https://immich.example", ApiKey = "secret",
                DirectAlbumIds = album.ToString("D"), EnableNativeDirect = true
            };
            var policy = new UserPolicy { IsAdministrator = true, EnableMediaPlayback = true };
            var administrator = new User { InternalId = 42 };
            var viewer = new User { InternalId = 43 };
            var viewerPolicy = new UserPolicy { EnableAllFolders = true, EnableMediaPlayback = true };
            var users = Stub<IUserManager>.Create((method, arguments) =>
                method.Name == "GetUserById" ? administrator :
                method.Name == "GetUserPolicy" ? (ReferenceEquals(arguments[0], viewer) ? viewerPolicy : policy) :
                method.Name == "GetUserList" ? new[] { administrator, viewer } : throw new InvalidOperationException(method.Name));
            var library = Stub<ILibraryManager>.Create((method, _) =>
                method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo>
                {
                    new VirtualFolderInfo { Name = DirectCatalog.LibraryName, ItemId = "10" }
                } : throw new InvalidOperationException(method.Name));
            var response = Stub<IResponse>.Create((method, _) =>
                method.Name == "AddHeader" ? null : throw new InvalidOperationException(method.Name));
            var request = Stub<IRequest>.Create((method, _) =>
                method.Name == "get_RemoteIp" ? IPAddress.Loopback :
                method.Name == "get_IsSocketConnectionLocal" ? (object)true :
                method.Name == "get_Response" ? response :
                method.Name == "get_Verb" ? verb :
                method.Name == "get_Headers" ? new QueryParamCollection(new Dictionary<string, string> { ["Range"] = "bytes=2-4" }) :
                method.Name == "get_CancellationToken" ? (object)CancellationToken.None :
                throw new InvalidOperationException(method.Name));
            var results = Stub<IHttpResultFactory>.Create((method, arguments) =>
                method.Name == "GetStaticResult" ? Task.FromResult(arguments[1]) :
                throw new InvalidOperationException(method.Name));
            var originals = 0;
            var contents = new List<TrackingContent>();
            var service = new DirectMediaService(users, results, library, () => settings, _ =>
                new ImmichClient(new Uri(settings.ServerUrl), settings.ApiKey, false, new Handler(message =>
                {
                    if (message.RequestUri.AbsolutePath == "/api/albums")
                        return Json("[{\"id\":\"" + album + "\",\"albumName\":\"Holiday\",\"assetCount\":" + (selected ? 1 : 0) + "}]");
                    if (message.RequestUri.AbsolutePath == "/api/albums/" + album)
                        return Json("{\"id\":\"" + album + "\",\"assetCount\":" + (selected ? 1 : 0) + ",\"assets\":[" +
                            (selected ? "{\"id\":\"" + asset + "\",\"type\":\"VIDEO\",\"originalFileName\":\"clip" + extension + "\"}" : "") + "]}");
                    originals++;
                    var offset = originals == 1 ? 0 : 2;
                    var count = originals == 1 ? 1 : 3;
                    Assert.Equal(originals == 1 ? "bytes=0-0" : "bytes=2-4", message.Headers.Range.ToString());
                    var content = new TrackingContent(originals == 1 ? new byte[] { 0 } : new byte[] { 2, 3, 4 });
                    contents.Add(content);
                    var result = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = content
                    };
                    result.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, 10);
                    return result;
                }))) { Request = request };
            var media = new GetDirectMedia
            {
                AlbumId = album, AssetId = asset, FileName = asset + extension.ToLowerInvariant(),
                Reference = DirectMediaReferences.Issue(settings, 42, album, asset)
            };
            var options = Assert.IsType<StaticResultOptions>(await service.Get(media));
            Assert.Equal(contentType, options.ContentType);
            Assert.Equal(verb == "HEAD", options.IsHeadRequest);
            Assert.True(options.SupportsRangeRequests);
            Assert.Equal(10, options.ContentLength);
            Assert.Equal(1, originals);
            if (verb == "GET")
            {
                using (var stream = await options.ContentFactory(0, 0, CancellationToken.None))
                using (var output = new MemoryStream())
                {
                    await stream.Stream.CopyToAsync(output);
                    Assert.Equal(new byte[] { 2, 3, 4 }, output.ToArray());
                }
                Assert.Equal(2, originals);
                var leases = new List<IDisposable>();
                try
                {
                    for (var index = 0; index < 4; index++)
                        leases.Add(await options.ContentFactory(2, 3, CancellationToken.None));
                    var beforeLimit = originals;
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        options.ContentFactory(2, 3, CancellationToken.None));
                    Assert.Equal(beforeLimit, originals);
                    leases[0].Dispose();
                    leases[0].Dispose();
                    using (await options.ContentFactory(2, 3, CancellationToken.None)) { }
                    Assert.Equal(beforeLimit + 1, originals);
                }
                finally
                {
                    foreach (var lease in leases) lease.Dispose();
                }
            }
            var completedOriginals = originals;
            selected = false;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                options.ContentFactory(2, 3, CancellationToken.None));
            settings.EnableNativeDirect = false;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                options.ContentFactory(2, 3, CancellationToken.None));
            Assert.Equal(completedOriginals, originals);
            Assert.All(contents, content => Assert.True(content.Disposed));
        }

        [Theory]
        [InlineData(null, 0, 10)]
        [InlineData("bytes=0-", 0, 10)]
        [InlineData("bytes=2-", 2, 8)]
        [InlineData("bytes=-3", 7, 3)]
        [InlineData("bytes=9-99", 9, 1)]
        [InlineData("bytes=2-4", 2, 3)]
        public async Task HttpRequestBoundsAreUsedEvenWhenTheSdkCallbackHasNoByteCount(string header, long offset, long count)
        {
            var album = Guid.NewGuid();
            var asset = Guid.NewGuid();
            var settings = new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret",
                DirectAlbumIds = album.ToString(), EnableNativeDirect = true };
            var users = Stub<IUserManager>.Create((method, _) => method.Name == "GetUserById" ? new User() :
                method.Name == "GetUserPolicy" ? new UserPolicy { IsAdministrator = true, EnableMediaPlayback = true } :
                method.Name == "GetUserList" ? Array.Empty<User>() : throw new InvalidOperationException(method.Name));
            var library = Stub<ILibraryManager>.Create((method, _) => method.Name == "GetVirtualFolders" ?
                new List<VirtualFolderInfo> { new VirtualFolderInfo { Name = DirectCatalog.LibraryName, ItemId = "10" } } :
                throw new InvalidOperationException(method.Name));
            var response = Stub<IResponse>.Create((method, _) => method.Name == "AddHeader" ? null : throw new InvalidOperationException(method.Name));
            var headers = new QueryParamCollection();
            if (header != null) headers.Add("Range", header);
            var request = Stub<IRequest>.Create((method, _) => method.Name == "get_RemoteIp" ? IPAddress.Loopback :
                method.Name == "get_IsSocketConnectionLocal" ? (object)true : method.Name == "get_Response" ? response :
                method.Name == "get_Verb" ? "GET" : method.Name == "get_Headers" ? headers :
                method.Name == "get_CancellationToken" ? (object)CancellationToken.None : throw new InvalidOperationException(method.Name));
            var results = Stub<IHttpResultFactory>.Create((method, args) => Task.FromResult(args[1]));
            var originals = 0;
            var service = new DirectMediaService(users, results, library, () => settings, _ =>
                new ImmichClient(new Uri(settings.ServerUrl), settings.ApiKey, false, new Handler(message =>
                {
                    if (message.RequestUri.AbsolutePath == "/api/albums")
                        return Json("[{\"id\":\"" + album + "\",\"albumName\":\"Holiday\",\"assetCount\":1}]");
                    if (message.RequestUri.AbsolutePath == "/api/albums/" + album)
                        return Json("{\"id\":\"" + album + "\",\"assetCount\":1,\"assets\":[{\"id\":\"" + asset +
                            "\",\"type\":\"VIDEO\",\"originalFileName\":\"clip.mp4\"}]}");
                    originals++;
                    var start = originals == 1 ? 0 : offset;
                    var bytes = originals == 1 ? 1 : count;
                    Assert.Equal("bytes=" + start + "-" + (start + bytes - 1), message.Headers.Range.ToString());
                    var result = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[bytes]) };
                    result.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + bytes - 1, 10);
                    return result;
                }))) { Request = request };
            var options = Assert.IsType<StaticResultOptions>(await service.Get(new GetDirectMedia
            {
                AlbumId = album, AssetId = asset, FileName = asset + ".mp4",
                Reference = DirectMediaReferences.Issue(settings, 42, album, asset)
            }));
            using (var stream = await options.ContentFactory(0, -1, CancellationToken.None))
            using (var output = new MemoryStream())
            {
                await stream.Stream.CopyToAsync(output);
                Assert.Equal(count, output.Length);
                Assert.Equal(count, stream.Length);
                Assert.Equal(10, stream.TotalLength);
            }
            Assert.Equal(2, originals);
        }

        private static HttpResponseMessage Json(string body) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> response;
            internal Handler(Func<HttpRequestMessage, HttpResponseMessage> response) => this.response = response;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
                Task.FromResult(response(request));
        }

        private sealed class TrackingContent : ByteArrayContent
        {
            internal TrackingContent(byte[] bytes) : base(bytes) { }
            internal bool Disposed { get; private set; }
            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }
    }
}
