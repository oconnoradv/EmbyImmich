using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Services;

namespace EmbyImmich
{
    [Route("/EmbyImmich/Direct/{AlbumId}/{AssetId}/{FileName}", "GET,HEAD")]
    [Authenticated(AllowLocalOnly = true)]
    public sealed class GetDirectMedia
    {
        public Guid AlbumId { get; set; }
        public Guid AssetId { get; set; }
        public string FileName { get; set; }
        public string Reference { get; set; }
    }

    public sealed class DirectMediaService : IService, IRequiresRequest
    {
        private static readonly SemaphoreSlim Streams = new SemaphoreSlim(4, 4);
        private readonly IUserManager users;
        private readonly IHttpResultFactory results;
        private readonly ILibraryManager library;
        private readonly Func<ImmichConfiguration> settingsProvider;
        private readonly Func<ImmichConfiguration, ImmichClient> clientFactory;
        private readonly string albumsRoot;

        public IRequest Request { get; set; }

        public DirectMediaService(IUserManager users, IHttpResultFactory results, ILibraryManager library,
            IServerConfigurationManager configuration)
            : this(users, results, library, () => Plugin.Instance.ReadSettings(), CreateClient,
                Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums")) { }

        internal DirectMediaService(IUserManager users, IHttpResultFactory results, ILibraryManager library,
            Func<ImmichConfiguration> settingsProvider, Func<ImmichConfiguration, ImmichClient> clientFactory,
            string albumsRoot = null)
        {
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.results = results ?? throw new ArgumentNullException(nameof(results));
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.settingsProvider = settingsProvider ?? throw new ArgumentNullException(nameof(settingsProvider));
            this.clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
            this.albumsRoot = albumsRoot;
        }

        public Task<object> Head(GetDirectMedia request) => Get(request);

        public async Task<object> Get(GetDirectMedia request)
        {
            if (Request == null) throw new UnauthorizedAccessException("An Emby request is required.");
            if (!IsLoopbackTransport(Request))
                throw new UnauthorizedAccessException("Direct media handoff is available only to actual loopback server connections.");

            var settings = settingsProvider();
            var owner = Authorize(request, settings);
            long length;
            string contentType;
            using (var client = clientFactory(settings))
            {
                var asset = await FindAssetAsync(client, settings, request.AlbumId, request.AssetId,
                    Request.CancellationToken).ConfigureAwait(false);
                RequireFileName(request.FileName, asset);
                contentType = ContentType(asset);
                length = await client.GetOriginalLengthAsync(request.AssetId, Request.CancellationToken).ConfigureAwait(false);
            }
            Authorize(request, settingsProvider());

            var range = MediaByteRange.Parse(Request.Headers?["Range"], length);
            Request.Response.AddHeader("Cache-Control", "private, no-cache");
            Request.Response.AddHeader("X-Content-Type-Options", "nosniff");
            return await results.GetStaticResult(Request, new StaticResultOptions
            {
                ContentType = contentType,
                ContentLength = length,
                SupportsRangeRequests = true,
                AllowPublicCache = false,
                AllowCacheTransform = false,
                IsHeadRequest = string.Equals(Request.Verb, "HEAD", StringComparison.OrdinalIgnoreCase),
                ContentFactory = async (callbackOffset, callbackLength, token) =>
                {
                    var current = settingsProvider();
                    var currentOwner = Authorize(request, current);
                    if (currentOwner != owner)
                        throw new UnauthorizedAccessException("The Direct media reference belongs to a different initiating administrator.");
                    var client = clientFactory(current);
                    var acquired = false;
                    var transferred = false;
                    try
                    {
                        acquired = await Streams.WaitAsync(0, token).ConfigureAwait(false);
                        if (!acquired) throw new InvalidOperationException("Too many Direct Immich streams are active.");
                        var currentAsset = await FindAssetAsync(client, current, request.AlbumId,
                            request.AssetId, token).ConfigureAwait(false);
                        RequireFileName(request.FileName, currentAsset);
                        if (!string.Equals(ContentType(currentAsset), contentType, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The Direct media type changed; refresh the catalog.");
                        Authorize(request, settingsProvider());
                        // The HTTP header defines the byte interval, independently of SDK callback sentinels.
                        var stream = await client.OpenOriginalRangeAsync(request.AssetId, range.Offset, range.Count, length, token)
                            .ConfigureAwait(false);
                        stream.Handlers = stream.Handlers.Concat(new IDisposable[] { client, new StreamLease() }).ToArray();
                        transferred = true;
                        return stream;
                    }
                    finally
                    {
                        if (!transferred)
                        {
                            client.Dispose();
                            if (acquired) Streams.Release();
                        }
                    }
                }
            }).ConfigureAwait(false);
        }

        private long Authorize(GetDirectMedia request, ImmichConfiguration settings)
        {
            if (!IsLoopbackTransport(Request))
                throw new UnauthorizedAccessException("Direct media handoff is available only to actual loopback server connections.");
            var owner = DirectMediaReferences.Validate(settings, request.AlbumId, request.AssetId, request.Reference);
            DirectCatalog.RequireAdministrator(users, owner);
            DirectCatalog.RequirePublishedLibrary(library, settings.DirectLibraryName, albumsRoot, settings.OutputRoot);
            return owner;
        }

        internal static async Task<ImmichAsset> FindAssetAsync(ImmichClient client, ImmichConfiguration settings,
            Guid albumId, Guid assetId, CancellationToken token)
        {
            var assets = await new DirectPreview(client, settings.DirectAlbumIds).GetAssetsAsync(albumId, token)
                .ConfigureAwait(false);
            return assets.SingleOrDefault(asset => asset.Id == assetId)
                ?? throw new UnauthorizedAccessException("The asset is no longer a member of the selected Direct album.");
        }

        private static void RequireFileName(string requested, ImmichAsset asset)
        {
            var extension = Path.GetExtension(asset.OriginalFileName);
            if (string.IsNullOrEmpty(extension) ||
                !string.Equals(requested, asset.Id.ToString("D") + extension.ToLowerInvariant(),
                    StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The Direct media file identifier is invalid.");
        }

        internal static bool IsLoopbackTransport(IRequest request)
        {
            if (request == null || !request.IsSocketConnectionLocal) return false;
            var address = request.RemoteIp;
            if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
            return address != null && IPAddress.IsLoopback(address);
        }

        internal static string ContentType(ImmichAsset asset)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (string.IsNullOrWhiteSpace(asset.OriginalFileName))
                throw new InvalidDataException("A Direct asset has no original filename.");
            var extension = Path.GetExtension(asset.OriginalFileName).ToLowerInvariant();
            if (asset.Type == "IMAGE")
            {
                switch (extension)
                {
                    case ".jpg": case ".jpeg": return "image/jpeg";
                    case ".png": return "image/png";
                    case ".gif": return "image/gif";
                    case ".webp": return "image/webp";
                    case ".avif": return "image/avif";
                    case ".heic": return "image/heic";
                    case ".heif": return "image/heif";
                }
            }
            else if (asset.Type == "VIDEO")
            {
                switch (extension)
                {
                    case ".mp4": case ".m4v": return "video/mp4";
                    case ".mov": return "video/quicktime";
                    case ".webm": return "video/webm";
                    case ".mkv": return "video/x-matroska";
                    case ".avi": return "video/x-msvideo";
                }
            }
            var safeExtension = extension.Length > 1 && extension.Length <= 12 &&
                extension.Substring(1).All(character => character >= 'a' && character <= 'z' || character >= '0' && character <= '9')
                ? extension : "(unknown extension)";
            var safeType = asset.Type == "IMAGE" || asset.Type == "VIDEO" ? asset.Type : "unknown type";
            throw new InvalidDataException("This format is not supported by the Direct catalog: " +
                safeType + " " + safeExtension + ". No filename is included.");
        }

        private static ImmichClient CreateClient(ImmichConfiguration settings) =>
            new ImmichClient(new Uri(settings.ServerUrl), settings.ApiKey, settings.AllowInsecureHttp);

        private sealed class StreamLease : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0) Streams.Release();
            }
        }
    }

    internal static class DirectMediaReferences
    {
        private const string Domain = "EmbyImmich.DirectMedia.Reference.v1";

        internal static string Issue(ImmichConfiguration settings, long owner, Guid album, Guid asset)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (owner <= 0 || album == Guid.Empty || asset == Guid.Empty)
                throw new ArgumentException("A Direct media reference needs an owner, album, and asset.");
            return "v1." + owner.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." +
                Sign(settings, owner, album, asset);
        }

        internal static long Validate(ImmichConfiguration settings, Guid album, Guid asset, string reference)
        {
            RequireAlbum(settings, album);
            var parts = (reference ?? string.Empty).Split('.');
            long owner;
            if (parts.Length != 3 || parts[0] != "v1" ||
                !long.TryParse(parts[1], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out owner) || owner <= 0 ||
                !FixedTimeEquals(parts[2], Sign(settings, owner, album, asset)))
                throw new UnauthorizedAccessException("The Direct media reference is invalid or no longer matches settings.");
            return owner;
        }

        internal static void RequireAlbum(ImmichConfiguration settings, Guid album)
        {
            if (settings == null || !settings.EnableNativeDirect || string.IsNullOrWhiteSpace(settings.DirectAlbumIds) ||
                !ImmichService.ParseAlbumIds(settings.DirectAlbumIds).Contains(album))
                throw new UnauthorizedAccessException("The album is not enabled for Direct media.");
        }

        internal static Task<Uri> GetLoopbackBaseUrlAsync(ImmichConfiguration settings,
            MediaBrowser.Controller.IServerApplicationHost serverHost, CancellationToken token)
        {
            if (serverHost == null) throw new ArgumentNullException(nameof(serverHost));
            var value = string.IsNullOrWhiteSpace(settings.EmbyPublicUrl)
                ? serverHost.GetLocalApiUrl("localhost")
                : settings.EmbyPublicUrl;
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new ArgumentException("Direct media requires an Emby HTTP(S) URL that resolves to loopback.");
            return Task.FromResult(uri);
        }

        internal static string GetMediaUrl(Uri baseUrl, Guid album, Guid asset, string extension, string reference)
        {
            if (baseUrl == null) throw new ArgumentNullException(nameof(baseUrl));
            if (string.IsNullOrWhiteSpace(extension) || extension.Length < 2 || extension[0] != '.' ||
                extension.Skip(1).Any(character => !char.IsLetterOrDigit(character)))
                throw new ArgumentException("A simple media file extension is required.", nameof(extension));
            return baseUrl.AbsoluteUri.TrimEnd('/') + "/EmbyImmich/Direct/" + album.ToString("D") + "/" +
                asset.ToString("D") + "/" + asset.ToString("D") + extension.ToLowerInvariant() +
                "?Reference=" + Uri.EscapeDataString(reference);
        }

        internal static bool IsMediaUrlFor(string value, Guid album, Guid asset, string extension)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(extension) || extension.Length < 2 || extension[0] != '.' ||
                extension.Skip(1).Any(character => !char.IsLetterOrDigit(character)))
                return false;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) ||
                !uri.AbsolutePath.EndsWith("/EmbyImmich/Direct/" + album.ToString("D") + "/" + asset.ToString("D") +
                    "/" + asset.ToString("D") + extension,
                    StringComparison.OrdinalIgnoreCase))
                return false;
            return uri.Query.StartsWith("?Reference=v1.", StringComparison.Ordinal) &&
                uri.Query.IndexOf('&') < 0;
        }

        private static string Sign(ImmichConfiguration settings, long owner, Guid album, Guid asset)
        {
            if (string.IsNullOrEmpty(settings.ApiKey))
                throw new UnauthorizedAccessException("Configure the Immich API key before creating Direct media references.");
            var binding = JsonSerializer.Serialize(new
            {
                settings.ServerUrl,
                settings.ApiKey,
                settings.AllowInsecureHttp,
                settings.DirectAlbumIds,
                settings.EnableNativeDirect,
                settings.EmbyPublicUrl
            });
            byte[] key;
            using (var derivation = new HMACSHA256(Encoding.UTF8.GetBytes(settings.ApiKey)))
                key = derivation.ComputeHash(Encoding.UTF8.GetBytes(Domain + "\0" + settings.ServerUrl));
            var message = Domain + "\0" + binding + "\0" +
                owner.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0" +
                album.ToString("D") + "\0" + asset.ToString("D");
            byte[] signature;
            using (var hmac = new HMACSHA256(key))
                signature = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
            return Base64Url(signature);
        }

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static bool FixedTimeEquals(string first, string second)
        {
            if (first == null || second == null || first.Length != second.Length) return false;
            var difference = 0;
            for (var index = 0; index < first.Length; index++) difference |= first[index] ^ second[index];
            return difference == 0;
        }
    }
}
