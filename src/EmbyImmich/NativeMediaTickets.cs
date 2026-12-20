using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EmbyImmich
{
    internal static class NativeMediaTickets
    {
        private static readonly byte[] Key = CreateKey();
        private static byte[] CreateKey()
        {
            var key = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(key);
            return key;
        }

        internal static Uri ValidateBaseUrl(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                (uri.Scheme != "https" && uri.Scheme != "http") ||
                !uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new ArgumentException("Specify Emby's loopback HTTP(S) URL inside the server container (for example http://127.0.0.1:8096). Include a path only if your server requires it.");
            return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        }

        internal static string Issue(ImmichConfiguration settings, long user, Guid album, Guid asset, DateTimeOffset now)
        {
            var expiry = now.AddMinutes(30).ToUnixTimeSeconds();
            var payload = user.ToString(CultureInfo.InvariantCulture) + "." + expiry.ToString(CultureInfo.InvariantCulture);
            return payload + "." + Sign(settings, album, asset, payload);
        }

        internal static long Validate(ImmichConfiguration settings, Guid album, Guid asset, string ticket, DateTimeOffset now)
        {
            var parts = (ticket ?? "").Split('.');
            long user, expiry;
            if (parts.Length != 3 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out user) || user <= 0 ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out expiry) ||
                expiry <= now.ToUnixTimeSeconds() || expiry > now.AddMinutes(30).ToUnixTimeSeconds() ||
                !Equal(parts[2], Sign(settings, album, asset, parts[0] + "." + parts[1])))
                throw new UnauthorizedAccessException("The native media ticket is invalid or expired; browse the album again.");
            return user;
        }

        private static string Sign(ImmichConfiguration settings, Guid album, Guid asset, string payload)
        {
            using (var hmac = new HMACSHA256(Key))
            {
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    payload, album, asset, settings.ServerUrl, settings.ApiKey,
                    settings.AllowInsecureHttp, settings.DirectAlbumIds, settings.EnableNativeDirect, settings.EmbyPublicUrl
                }));
                return Convert.ToBase64String(hmac.ComputeHash(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            }
        }

        private static bool Equal(string first, string second)
        {
            if (first.Length != second.Length) return false;
            var difference = 0;
            for (var index = 0; index < first.Length; index++) difference |= first[index] ^ second[index];
            return difference == 0;
        }

        internal static void RequireAlbum(ImmichConfiguration settings, Guid album)
        {
            if (!settings.EnableNativeDirect || string.IsNullOrWhiteSpace(settings.DirectAlbumIds) ||
                !ImmichService.ParseAlbumIds(settings.DirectAlbumIds).Contains(album))
                throw new UnauthorizedAccessException("The album is not enabled for native direct serving.");
        }
    }
}
