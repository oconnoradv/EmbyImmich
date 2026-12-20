using System;
using System.Net;
using MediaBrowser.Model.Net;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class MediaByteRangeTests
    {
        [Theory]
        [InlineData(null, 0, 10)]
        [InlineData("bytes=0-", 0, 10)]
        [InlineData("bytes=2-4", 2, 3)]
        [InlineData("bytes=2-", 2, 8)]
        [InlineData("bytes=-3", 7, 3)]
        [InlineData("bytes=-20", 0, 10)]
        [InlineData("bytes=9-999", 9, 1)]
        public void NormalizesSingleHttpRanges(string header, long offset, long count)
        {
            var range = MediaByteRange.Parse(header, 10);
            Assert.Equal(offset, range.Offset);
            Assert.Equal(count, range.Count);
        }

        [Theory]
        [InlineData("bytes=10-")]
        [InlineData("bytes=11-12")]
        [InlineData("bytes=4-2")]
        [InlineData("bytes=-0")]
        [InlineData("bytes=0-1,4-5")]
        [InlineData("items=0-1")]
        [InlineData("bytes=9223372036854775808-")]
        public void InvalidOrUnsupportedRangesAre416(string header)
        {
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable,
                Assert.Throws<HttpException>(() => MediaByteRange.Parse(header, 10)).StatusCode);
        }

        [Fact]
        public void LargeBoundsDoNotOverflow()
        {
            var range = MediaByteRange.Parse("bytes=1-9223372036854775807", long.MaxValue);
            Assert.Equal(1, range.Offset);
            Assert.Equal(long.MaxValue - 1, range.Count);
        }
    }
}
