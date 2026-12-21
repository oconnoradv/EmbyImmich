using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class NativeServingTests
    {
        private static readonly Guid Photo = Guid.Parse("b1111111-1111-4111-8111-111111111111");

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

        private static ImmichClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
            new ImmichClient(new Uri("https://immich.example"), "secret", false, new Handler(respond));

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
