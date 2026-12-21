using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class DirectMediaVerificationTests
    {
        [Theory]
        [InlineData("missing")]
        [InlineData("remote")]
        [InlineData("missing-file")]
        [InlineData("blank")]
        [InlineData("custom")]
        [InlineData("concurrent-custom")]
        public async Task DirectPhotoRefreshRegistersMissingPreviewWithoutReplacingCustomArtwork(string mode)
        {
            var directoryPath = Path.Combine(Environment.CurrentDirectory, ".photo-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directoryPath);
            try
            {
                var photo = new Photo { Path = "http://localhost/original-photo.jpg" };
                var originalPath = photo.Path;
                var custom = Path.Combine(directoryPath, "custom.png");
                File.WriteAllText(custom, "custom");
                void SetCustom() => photo.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = custom }, 0);
                if (mode == "custom") SetCustom();
                if (mode == "remote" || mode == "missing-file" || mode == "blank")
                    photo.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path =
                        mode == "remote" ? "http://localhost/preview.jpg" :
                        mode == "missing-file" ? Path.Combine(directoryPath, "missing.jpg") : "" }, 0);
                var options = new MediaBrowser.Model.Configuration.LibraryOptions();
                var updates = 0;
                Photo stored = null;
                var library = Stub<MediaBrowser.Controller.Library.ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name == "GetLibraryOptions") return options;
                    if (method.Name == "UpdateImages")
                    {
                        Assert.Same(photo, arguments[0]);
                        stored = new Photo { InternalId = photo.InternalId, ImageInfos = photo.ImageInfos };
                        updates++;
                        return null;
                    }
                    Assert.Equal("GetItemList", method.Name);
                    var query = Assert.IsType<MediaBrowser.Controller.Entities.InternalItemsQuery>(arguments[0]);
                    Assert.Equal(photo.InternalId, Assert.Single(query.ItemIds));
                    Assert.False(query.GroupByPresentationUniqueKey);
                    return new BaseItem[] { stored };
                });
                var saves = 0;
                var providers = Stub<MediaBrowser.Controller.Providers.IProviderManager>.Create((method, arguments) =>
                {
                    Assert.Equal("SaveImage", method.Name);
                    Assert.Same(photo, arguments[0]); Assert.Same(options, arguments[1]);
                    Assert.Equal(ImageType.Primary, arguments[4]);
                    var cache = Path.Combine(directoryPath, "cached.jpg");
                    using (var output = File.Create(cache)) ((Stream)arguments[2]).CopyTo(output);
                    photo.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = cache }, 0);
                    saves++; return Task.CompletedTask;
                });
                var reads = 0;
                var directory = new MediaBrowser.Controller.Providers.DirectoryService(
                    Stub<MediaBrowser.Model.IO.IFileSystem>.Create((_, __) => null));
                Task<MediaBrowser.Controller.Providers.DynamicImageResponse> Read()
                {
                    reads++;
                    if (mode == "concurrent-custom") SetCustom();
                    return Task.FromResult(new MediaBrowser.Controller.Providers.DynamicImageResponse
                    { Stream = new MemoryStream(new byte[] { 255, 216, 255, 217 }), Format = ImageFormat.Jpg });
                }
                await DirectMediaVerification.CachePhotoIfMissingAsync(photo, Read, library, providers, directory, CancellationToken.None);
                var preserveCustom = mode == "custom" || mode == "concurrent-custom";
                Assert.Equal(preserveCustom ? 0 : 1, saves);
                Assert.Equal(saves, updates);
                Assert.Equal(mode == "custom" ? 0 : 1, reads);
                Assert.Equal(originalPath, photo.Path);
                Assert.True(File.Exists(photo.GetImageInfo(ImageType.Primary, 0).Path));
                if (preserveCustom) Assert.Equal(custom, photo.GetImageInfo(ImageType.Primary, 0).Path);
            }
            finally { Directory.Delete(directoryPath, true); }
        }

        [Theory]
        [InlineData("not-cached")]
        [InlineData("not-persisted")]
        [InlineData("persisted-remote")]
        public async Task PhotoCachingRejectsMissingLocalCacheOrPersistedMetadata(string failure)
        {
            var directoryPath = Path.Combine(Environment.CurrentDirectory, ".photo-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directoryPath);
            try
            {
                var photo = new Photo { InternalId = 123 };
                var cache = Path.Combine(directoryPath, "cached.jpg");
                File.WriteAllBytes(cache, new byte[] { 255, 216, 255, 217 });
                var providers = Stub<MediaBrowser.Controller.Providers.IProviderManager>.Create((method, _) =>
                {
                    Assert.Equal("SaveImage", method.Name);
                    if (failure != "not-cached")
                        photo.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = cache }, 0);
                    return Task.CompletedTask;
                });
                var library = Stub<MediaBrowser.Controller.Library.ILibraryManager>.Create((method, _) =>
                {
                    if (method.Name == "GetLibraryOptions") return new MediaBrowser.Model.Configuration.LibraryOptions();
                    if (method.Name == "UpdateImages") return null;
                    Assert.Equal("GetItemList", method.Name);
                    return failure == "not-persisted" ? Array.Empty<BaseItem>() : new BaseItem[]
                    {
                        new Photo { InternalId = photo.InternalId, ImageInfos = new[]
                        {
                            new ItemImageInfo { Type = ImageType.Primary, Path = "http://localhost/preview.jpg" }
                        } }
                    };
                });
                var directory = new MediaBrowser.Controller.Providers.DirectoryService(
                    Stub<MediaBrowser.Model.IO.IFileSystem>.Create((_, __) => null));
                var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    DirectMediaVerification.CachePhotoIfMissingAsync(photo,
                        () => Task.FromResult(new MediaBrowser.Controller.Providers.DynamicImageResponse
                        { Stream = new MemoryStream(new byte[] { 255, 216, 255, 217 }), Format = ImageFormat.Jpg }),
                        library, providers, directory, CancellationToken.None));
                Assert.Contains(failure == "not-cached" ? "did not cache" : "did not persist", error.Message);
            }
            finally { Directory.Delete(directoryPath, true); }
        }

        [Fact]
        public async Task PhotoSaveSuppliesResolvedLibraryOptionsAndAnEmptyGeneratedItemArray()
        {
            var photo = new Photo();
            var options = new MediaBrowser.Model.Configuration.LibraryOptions();
            var calls = 0;
            var providers = Stub<MediaBrowser.Controller.Providers.IProviderManager>.Create((method, arguments) =>
            {
                Assert.Equal("SaveImage", method.Name);
                Assert.Same(photo, arguments[0]); Assert.Same(options, arguments[1]);
                Assert.Equal("image/jpeg", ((ReadOnlyMemory<char>)arguments[3]).ToString());
                Assert.Equal(ImageType.Primary, arguments[4]); Assert.Equal(0, arguments[5]);
                Assert.Empty(Assert.IsType<long[]>(arguments[6])); Assert.NotNull(arguments[7]);
                Assert.True((bool)arguments[8]); calls++;
                return Task.CompletedTask;
            });
            var directory = new MediaBrowser.Controller.Providers.DirectoryService(
                Stub<MediaBrowser.Model.IO.IFileSystem>.Create((method, _) => throw new InvalidOperationException(method.Name)));
            using (var stream = new MemoryStream(new byte[] { 1 }))
            {
                var response = new MediaBrowser.Controller.Providers.DynamicImageResponse { Stream = stream, Format = ImageFormat.Jpg };
                await DirectMediaVerification.SavePhotoAsync(photo, options, response, providers, directory, CancellationToken.None);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    DirectMediaVerification.SavePhotoAsync(photo, null, response, providers, directory, CancellationToken.None));
                Assert.Equal(1, calls);
            }
        }

        [Theory]
        [InlineData("missing-stream")]
        [InlineData("missing-duration")]
        [InlineData("missing-container")]
        [InlineData("missing-dimensions")]
        [InlineData(null)]
        public void VideoReadinessRequiresActualProbeMetadata(string missing)
        {
            var source = new MediaSourceInfo
            {
                Container = missing == "missing-container" ? null : "mp4",
                RunTimeTicks = missing == "missing-duration" ? null : (long?)TimeSpan.FromSeconds(5).Ticks,
                MediaStreams = new List<MediaStream>()
            };
            if (missing != "missing-stream")
                source.MediaStreams.Add(new MediaStream { Type = MediaStreamType.Video, Codec = "h264",
                    Width = missing == "missing-dimensions" ? 0 : 1920, Height = 1080 });
            if (missing == null) DirectMediaVerification.VerifyVideo(source);
            else Assert.Throws<InvalidDataException>(() => DirectMediaVerification.VerifyVideo(source));
        }

        [Fact]
        public void CompetingOrExternalVideoSourcesCannotPassVerification()
        {
            var source = new MediaSourceInfo { Path = "http://localhost/media",
                Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http, IsRemote = true,
                SupportsDirectPlay = true, SupportsDirectStream = true, SupportsTranscoding = true };
            Assert.Same(source, DirectMediaVerification.SingleVideoSource(new List<MediaSourceInfo> { source }, source.Path));
            Assert.Throws<InvalidDataException>(() =>
                DirectMediaVerification.SingleVideoSource(new List<MediaSourceInfo> { source, source }, source.Path));
            source.Path = "https://external.example/media";
            Assert.Throws<InvalidDataException>(() =>
                DirectMediaVerification.SingleVideoSource(new List<MediaSourceInfo> { source }, source.Path));
        }

        [Theory]
        [InlineData("remote")]
        [InlineData("missing")]
        [InlineData("undecodable")]
        [InlineData(null)]
        public void PhotoReadinessRequiresAnEmbyCachedAndDecodedPrimaryImage(string failure)
        {
            var photo = new Photo { ImageInfos = failure == "missing" ? Array.Empty<ItemImageInfo>() :
                new[] { new ItemImageInfo { Type = ImageType.Primary,
                    Path = failure == "remote" ? "http://localhost/remote" : Path.Combine(Environment.CurrentDirectory, "cached.jpg") } } };
            var imageProcessor = Stub<IImageProcessor>.Create((method, _) =>
                method.Name == "GetImageSize" ? new ImageSize { Width = failure == "undecodable" ? 0 : 640, Height = 480 } :
                throw new InvalidOperationException(method.Name));
            if (failure == null) DirectMediaVerification.VerifyPhoto(photo, imageProcessor);
            else Assert.Throws<InvalidDataException>(() => DirectMediaVerification.VerifyPhoto(photo, imageProcessor));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PhotoMustRenderThroughTheImageEndpointProcessorNotJustReportDimensions(bool renders)
        {
            var photo = new Photo { ImageInfos = new[] { new ItemImageInfo { Type = ImageType.Primary,
                Path = Path.Combine(Environment.CurrentDirectory, "cached.jpg") } } };
            var processor = Stub<IImageProcessor>.Create((method, arguments) =>
            {
                if (method.Name == "GetImageSize") return new ImageSize { Width = 640, Height = 480 };
                Assert.Equal("ProcessImage", method.Name);
                var options = Assert.IsType<ImageProcessingOptions>(arguments[0]);
                Assert.Same(photo, options.Item);
                Assert.Equal(512, options.MaxWidth);
                Assert.Equal(512, options.MaxHeight);
                Assert.Equal(ImageFormat.Jpg, Assert.Single(options.SupportedOutputFormats));
                if (!renders) return Task.FromException(new InvalidDataException("Image decoding failed"));
                ((Stream)arguments[1]).Write(new byte[] { 255, 216, 255, 217 }, 0, 4);
                return Task.CompletedTask;
            });
            if (renders) await DirectMediaVerification.VerifyPhotoAsync(photo, processor, CancellationToken.None);
            else await Assert.ThrowsAsync<InvalidDataException>(() =>
                DirectMediaVerification.VerifyPhotoAsync(photo, processor, CancellationToken.None));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ServerHandoffVerificationRejectsFakeSuccessOrWrongRange(bool valid)
        {
            using (var http = new HttpClient(new Handler(request =>
            {
                Assert.Equal("bytes=0-0", request.Headers.Range.ToString());
                var response = new HttpResponseMessage(valid ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(valid ? new byte[] { 42 } : new byte[] { 42, 43 })
                };
                if (valid) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 100);
                return response;
            })))
            {
                if (valid) await DirectMediaVerification.VerifyHandoffAsync(http, "http://localhost:8096/media", CancellationToken.None);
                else await Assert.ThrowsAsync<InvalidDataException>(() =>
                    DirectMediaVerification.VerifyHandoffAsync(http, "http://localhost:8096/media", CancellationToken.None));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    DirectMediaVerification.VerifyHandoffAsync(http, "https://remote.example/media", CancellationToken.None));
            }
        }

        [Fact]
        public async Task FailedMediaVerificationFailsRefreshInsteadOfReportingGreenIndexOnlyCompletion()
        {
            using (var jobs = new RefreshJobs(new SemaphoreSlim(1, 1), _ => { }))
            {
                jobs.Start("Direct", () => "secret", (_, token) =>
                {
                    DirectMediaVerification.VerifyVideo(new MediaSourceInfo());
                    return Task.CompletedTask;
                });
                await jobs.Work;
                Assert.Equal("Failed", jobs.Read().DirectStatus.State);
                Assert.Contains("probe", jobs.Read().DirectStatus.Error);
                Assert.Null(jobs.Read().DirectStatus.MediaVerification);
            }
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
