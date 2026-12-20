using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Drawing;

namespace EmbyImmich
{
    /// <summary>A read-only client for the authenticated account's album list.</summary>
    public sealed class ImmichClient : IDisposable
    {
        private const int MaxAlbumResponseBytes = 16 * 1024 * 1024;
        private static readonly byte[] ProcessKey = CreateProcessKey();
        private readonly HttpClient http;
        private readonly Uri albumsUri;
        private readonly Uri apiRoot;
        private readonly string apiKey;
        internal string ServerIdentity => apiRoot.AbsoluteUri;
        internal string AccountBinding
        {
            get
            {
                using (var hmac = new HMACSHA256(ProcessKey))
                    return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(apiKey)));
            }
        }

        private static byte[] CreateProcessKey()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return bytes;
        }

        public ImmichClient(Uri server, string apiKey, bool allowInsecureHttp = false)
            : this(server, apiKey, allowInsecureHttp, new HttpClientHandler { AllowAutoRedirect = false })
        {
        }

        internal ImmichClient(Uri server, string apiKey, bool allowInsecureHttp, HttpMessageHandler handler)
        {
            if (server == null || !server.IsAbsoluteUri ||
                (server.Scheme != Uri.UriSchemeHttps && !(allowInsecureHttp && server.Scheme == Uri.UriSchemeHttp)) ||
                !string.IsNullOrEmpty(server.UserInfo) || !string.IsNullOrEmpty(server.Query) ||
                !string.IsNullOrEmpty(server.Fragment))
                throw new ArgumentException("Specify an HTTPS Immich server URL without credentials, query, or fragment.", nameof(server));
            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.IndexOfAny(new[] { '\r', '\n' }) >= 0)
                throw new ArgumentException("Specify an Immich API key.", nameof(apiKey));
            if (handler == null) throw new ArgumentNullException(nameof(handler));

            var root = server.AbsoluteUri.TrimEnd('/') + "/";
            apiRoot = new Uri(new Uri(root), "api/");
            albumsUri = new Uri(apiRoot, "albums");
            this.apiKey = apiKey;
            http = new HttpClient(handler, true);
        }

        public async Task<IReadOnlyList<ImmichAlbum>> GetAlbumsAsync(CancellationToken cancellationToken)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, albumsUri))
            using (var json = await SendJsonAsync(request, cancellationToken).ConfigureAwait(false))
                return ParseAlbums(json.RootElement);
        }

        public async Task<IReadOnlyList<ImmichAsset>> GetAlbumAssetsAsync(ImmichAlbum album, CancellationToken cancellationToken)
        {
            if (album == null) throw new ArgumentNullException(nameof(album));
            if (album.Id == Guid.Empty || album.AssetCount < 0) throw new ArgumentException("Invalid album.", nameof(album));
            var assets = new List<ImmichAsset>();
            var seen = new HashSet<Guid>();
            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, "albums/" + album.Id)))
            using (var json = await SendJsonAsync(request, cancellationToken).ConfigureAwait(false))
            {
                var root = json.RootElement;
                JsonElement id, count, items;
                Guid returnedId;
                int returnedCount;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("id", out id) || id.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(id.GetString(), out returnedId) || returnedId != album.Id ||
                    !root.TryGetProperty("assetCount", out count) || count.ValueKind != JsonValueKind.Number ||
                    !count.TryGetInt32(out returnedCount) || returnedCount != album.AssetCount)
                    throw new InvalidDataException("Immich album changed or returned invalid details; retry the export.");
                if (root.TryGetProperty("assets", out items) && items.ValueKind == JsonValueKind.Array)
                {
                    AddAssets(items, assets, seen);
                    return VerifyAssetCount(album, assets);
                }
            }

            var page = 1;
            while (true)
            {
                if (page > 1000) throw new InvalidDataException("Immich asset inventory exceeded the page limit.");
                using (var request = new HttpRequestMessage(HttpMethod.Post, new Uri(apiRoot, "search/metadata")))
                {
                    // This endpoint is a read-only search despite using POST.
                    request.Content = new StringContent("{\"albumIds\":[\"" + album.Id + "\"],\"page\":" + page + ",\"size\":250}", Encoding.UTF8, "application/json");
                    using (var json = await SendJsonAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        JsonElement result, items, next;
                        var root = json.RootElement;
                        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("assets", out result) ||
                            result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("items", out items) ||
                            items.ValueKind != JsonValueKind.Array || !result.TryGetProperty("nextPage", out next))
                            throw new InvalidDataException("Immich returned an invalid asset search response.");
                        AddAssets(items, assets, seen);
                        if (next.ValueKind == JsonValueKind.Null) break;
                        int nextPage;
                        if (next.ValueKind != JsonValueKind.String || !int.TryParse(next.GetString(), out nextPage) || nextPage != page + 1)
                            throw new InvalidDataException("Immich returned an invalid asset search page.");
                        page = nextPage;
                    }
                }
            }
            return VerifyAssetCount(album, assets);
        }

        public async Task CopyOriginalAsync(Guid assetId, Stream output, CancellationToken cancellationToken)
        {
            await CopyOriginalAsync(assetId, output, null, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<long> GetOriginalLengthAsync(Guid assetId, CancellationToken token)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, "assets/" + assetId + "/original")))
            {
                request.Headers.Add("x-api-key", apiKey);
                request.Headers.Range = new RangeHeaderValue(0, 0);
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    long? length;
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = response.Content.Headers.ContentRange;
                        if (range == null || range.Unit != "bytes" || range.From != 0 || range.To != 0)
                            throw new InvalidDataException("Immich returned an invalid media range.");
                        length = range.Length;
                    }
                    else if (response.StatusCode == HttpStatusCode.OK) length = response.Content.Headers.ContentLength;
                    else throw new HttpRequestException("Immich media probe failed with HTTP " + (int)response.StatusCode + ".");
                    if (!length.HasValue || length.Value <= 0)
                        throw new InvalidDataException("Immich media has no valid content length.");
                    return length.Value;
                }
            }
        }

        internal async Task<ImmichPreviewImage> GetPreviewImageAsync(Guid assetId, CancellationToken token)
        {
            const int maximum = 16 * 1024 * 1024;
            if (assetId == Guid.Empty) throw new ArgumentException("Invalid asset ID.", nameof(assetId));
            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, "assets/" + assetId + "/thumbnail?size=preview")))
            {
                request.Headers.Add("x-api-key", apiKey);
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                        throw new HttpRequestException("Immich asset preview failed with HTTP 403. Check asset.view permission on the saved Immich API key and access to this album/asset; asset read/download permissions alone do not permit thumbnails.");
                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new HttpRequestException("Immich asset preview failed with HTTP " + (int)response.StatusCode + ".");
                    var declared = response.Content.Headers.ContentLength;
                    if (declared > maximum || declared == 0)
                        throw new InvalidDataException("Immich asset preview has an invalid size.");
                    var bytes = new MemoryStream();
                    var transferred = false;
                    try
                    {
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            var buffer = new byte[8192];
                            int count;
                            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
                            {
                                if (bytes.Length + count > maximum)
                                    throw new InvalidDataException("Immich asset preview exceeds the 16 MiB limit.");
                                bytes.Write(buffer, 0, count);
                            }
                        }
                        if (declared.HasValue && declared.Value != bytes.Length)
                            throw new InvalidDataException("Immich asset preview was incomplete.");
                        var prefix = new byte[(int)Math.Min(bytes.Length, 12)];
                        bytes.Position = 0;
                        bytes.Read(prefix, 0, prefix.Length);
                        var format = PreviewFormat(prefix, response.Content.Headers.ContentType?.MediaType);
                        bytes.Position = 0;
                        transferred = true;
                        return new ImmichPreviewImage { Stream = bytes, Format = format };
                    }
                    finally { if (!transferred) bytes.Dispose(); }
                }
            }
        }

        private static ImageFormat PreviewFormat(byte[] bytes, string contentType)
        {
            if (contentType == "image/jpeg" && bytes.Length >= 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255)
                return ImageFormat.Jpg;
            if (contentType == "image/png" && bytes.Length >= 8 && bytes[0] == 137 &&
                Encoding.ASCII.GetString(bytes, 1, 7) == "PNG\r\n\u001a\n")
                return ImageFormat.Png;
            if (contentType == "image/webp" && bytes.Length >= 12 &&
                Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP")
                return ImageFormat.Webp;
            throw new InvalidDataException("Immich did not return a supported JPEG, PNG, or WebP asset preview.");
        }

        internal async Task<StreamHandler> OpenOriginalRangeAsync(Guid assetId, long offset, long count, long total, CancellationToken token)
        {
            if (offset < 0 || count <= 0 || offset > total - count) throw new ArgumentException("Invalid media range.");
            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, "assets/" + assetId + "/original")))
            {
                request.Headers.Add("x-api-key", apiKey);
                request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
                var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                var transferred = false;
                try
                {
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = response.Content.Headers.ContentRange;
                        if (range == null || range.Unit != "bytes" || range.From != offset || range.To != offset + count - 1 || range.Length != total)
                            throw new InvalidDataException("Immich returned a mismatched media range.");
                    }
                    else if (response.StatusCode != HttpStatusCode.OK || offset != 0 || count != total)
                        throw new HttpRequestException("Immich did not honor the requested media range (HTTP " + (int)response.StatusCode + ").");
                    if (response.Content.Headers.ContentLength != count)
                        throw new InvalidDataException("Immich returned a mismatched media length.");
                    var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    var result = new StreamHandler { Stream = stream, Length = count, TotalLength = total, Handlers = new IDisposable[] { response } };
                    transferred = true;
                    return result;
                }
                finally { if (!transferred) response.Dispose(); }
            }

        }

        internal async Task CheckAssetReadAndDownloadAsync(Guid assetId, CancellationToken cancellationToken, bool requirePhotoPreview = false)
        {
            if (assetId == Guid.Empty) throw new ArgumentException("Invalid asset ID.", nameof(assetId));
            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, "assets/" + assetId)))
            using (var json = await SendJsonAsync(request, cancellationToken).ConfigureAwait(false))
            {
                JsonElement id;
                Guid actual;
                if (json.RootElement.ValueKind != JsonValueKind.Object ||
                    !json.RootElement.TryGetProperty("id", out id) || id.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(id.GetString(), out actual) || actual != assetId)
                    throw new InvalidDataException("Immich returned invalid asset details.");
            }

            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, "assets/" + assetId + "/original")))
            {
                request.Headers.Add("x-api-key", apiKey);
                request.Headers.Range = new RangeHeaderValue(0, 0);
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.PartialContent)
                        throw new HttpRequestException("Immich original download permission check failed with HTTP " + (int)response.StatusCode + ".");
                }
            }
            if (requirePhotoPreview)
            {
                var preview = await GetPreviewImageAsync(assetId, cancellationToken).ConfigureAwait(false);
                preview.Stream.Dispose();
            }
        }

        internal async Task<bool> IsAssetMissingOrInaccessibleAsync(Guid assetId, CancellationToken cancellationToken)
        {
            if (assetId == Guid.Empty) throw new ArgumentException("Invalid asset ID.", nameof(assetId));
            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, "assets/" + assetId)))
            {
                request.Headers.Add("x-api-key", apiKey);
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    if (response.StatusCode == HttpStatusCode.OK) return false;
                    if (response.StatusCode == HttpStatusCode.BadRequest || response.StatusCode == HttpStatusCode.NotFound) return true;
                    throw new HttpRequestException("Immich asset availability check failed with HTTP " + (int)response.StatusCode + ".");
                }
            }
        }

        internal async Task CopyOriginalAsync(Guid assetId, Stream output, long? maxBytes, CancellationToken cancellationToken)
        {
            if (assetId == Guid.Empty) throw new ArgumentException("Invalid asset ID.", nameof(assetId));
            if (output == null) throw new ArgumentNullException(nameof(output));
            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiRoot, "assets/" + assetId + "/original")))
            {
                request.Headers.Add("x-api-key", apiKey);
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new HttpRequestException("Immich original download failed with HTTP " + (int)response.StatusCode + ".");
                    if (maxBytes.HasValue && response.Content.Headers.ContentLength > maxBytes.Value)
                        throw new InvalidDataException("This asset exceeds the direct preview size limit.");
                    long total = 0;
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        var buffer = new byte[81920];
                        int count;
                        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) != 0)
                        {
                            if (maxBytes.HasValue && total + count > maxBytes.Value)
                                throw new InvalidDataException("This asset exceeds the direct preview size limit.");
                            await output.WriteAsync(buffer, 0, count, cancellationToken).ConfigureAwait(false);
                            total += count;
                        }
                    }
                    if (response.Content.Headers.ContentLength.HasValue && total != response.Content.Headers.ContentLength.Value)
                        throw new InvalidDataException("Immich original download was incomplete.");
                }
            }
        }

        private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Add("x-api-key", apiKey);
            using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new HttpRequestException("Immich request failed with HTTP " + (int)response.StatusCode + ".");
                if (response.Content.Headers.ContentLength > MaxAlbumResponseBytes)
                    throw new InvalidDataException("Immich response exceeds the size limit.");
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var bytes = new MemoryStream())
                {
                    var buffer = new byte[8192];
                    int count;
                    while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) != 0)
                    {
                        if (bytes.Length + count > MaxAlbumResponseBytes)
                            throw new InvalidDataException("Immich response exceeds the size limit.");
                        bytes.Write(buffer, 0, count);
                    }
                    bytes.Position = 0;
                    return await JsonDocument.ParseAsync(bytes, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static void AddAssets(JsonElement items, List<ImmichAsset> assets, HashSet<Guid> seen)
        {
            foreach (var item in items.EnumerateArray())
            {
                JsonElement idValue, typeValue, nameValue;
                Guid id;
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("id", out idValue) || idValue.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(idValue.GetString(), out id) || id == Guid.Empty || !seen.Add(id) ||
                    !item.TryGetProperty("type", out typeValue) || typeValue.ValueKind != JsonValueKind.String ||
                    (typeValue.GetString() != "IMAGE" && typeValue.GetString() != "VIDEO") ||
                    !item.TryGetProperty("originalFileName", out nameValue) || nameValue.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(nameValue.GetString()))
                    throw new InvalidDataException("Immich returned an invalid or unsupported asset entry.");
                assets.Add(new ImmichAsset { Id = id, Type = typeValue.GetString(), OriginalFileName = nameValue.GetString(),
                    Checksum = OptionalString(item, "checksum"), UpdatedAt = OptionalString(item, "updatedAt") });
            }

        }

        private static string OptionalString(JsonElement item, string name)
        {
            if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException("Immich returned invalid asset version metadata.");
            return value.GetString();
        }

        private static IReadOnlyList<ImmichAsset> VerifyAssetCount(ImmichAlbum album, List<ImmichAsset> assets)
        {
            if (assets.Count != album.AssetCount)
                throw new InvalidDataException("Immich returned an incomplete album inventory; no export was started.");
            return assets;
        }

        private static IReadOnlyList<ImmichAlbum> ParseAlbums(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Immich returned an invalid album list.");

            var albums = new List<ImmichAlbum>();
            var ids = new HashSet<Guid>();
            foreach (var item in root.EnumerateArray())
            {
                Guid id;
                Guid? thumbnail = null;
                JsonElement idValue, nameValue, countValue, thumbnailValue;
                int assetCount;
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("id", out idValue) || idValue.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(idValue.GetString(), out id) || id == Guid.Empty || !ids.Add(id) ||
                    !item.TryGetProperty("albumName", out nameValue) || nameValue.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("assetCount", out countValue) || countValue.ValueKind != JsonValueKind.Number ||
                    !countValue.TryGetInt32(out assetCount) || assetCount < 0)
                    throw new InvalidDataException("Immich returned an invalid album entry.");
                if (item.TryGetProperty("albumThumbnailAssetId", out thumbnailValue) && thumbnailValue.ValueKind != JsonValueKind.Null)
                {
                    Guid parsed;
                    if (thumbnailValue.ValueKind != JsonValueKind.String || !Guid.TryParse(thumbnailValue.GetString(), out parsed) || parsed == Guid.Empty)
                        throw new InvalidDataException("Immich returned an invalid album thumbnail ID.");
                    thumbnail = parsed;
                }
                albums.Add(new ImmichAlbum(id, nameValue.GetString(), assetCount, thumbnail));
            }
            return albums;
        }

        public void Dispose() => http.Dispose();
    }

    internal sealed class ImmichPreviewImage
    {
        internal MemoryStream Stream { get; set; }
        internal ImageFormat Format { get; set; }
    }
}
