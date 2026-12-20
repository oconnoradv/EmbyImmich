using System;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using MediaBrowser.Model.Net;

namespace EmbyImmich
{
    internal sealed class MediaByteRange
    {
        internal long Offset { get; private set; }
        internal long Count { get; private set; }

        internal static MediaByteRange Parse(string header, long length)
        {
            if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (string.IsNullOrWhiteSpace(header)) return new MediaByteRange { Count = length };
            RangeHeaderValue range;
            if (!RangeHeaderValue.TryParse(header, out range) ||
                !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1)
                throw Invalid();
            var requested = range.Ranges.Single();
            if (!requested.From.HasValue)
            {
                if (!requested.To.HasValue || requested.To.Value <= 0) throw Invalid();
                var count = Math.Min(requested.To.Value, length);
                return new MediaByteRange { Offset = length - count, Count = count };
            }
            var offset = requested.From.Value;
            if (offset < 0 || offset >= length) throw Invalid();
            var last = Math.Min(requested.To ?? length - 1, length - 1);
            if (last < offset) throw Invalid();
            return new MediaByteRange { Offset = offset, Count = last - offset + 1 };
        }

        private static HttpException Invalid() => new HttpException("The requested media byte range is not satisfiable.")
        {
            StatusCode = HttpStatusCode.RequestedRangeNotSatisfiable
        };
    }
}
