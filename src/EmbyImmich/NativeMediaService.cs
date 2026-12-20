using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.IO;

namespace EmbyImmich
{
    [Route("/EmbyImmich/Native/{AlbumId}/{AssetId}", "GET,HEAD")]
    [Authenticated(AllowLocal = true)]
    public sealed class GetNativeMedia
    {
        public Guid AlbumId { get; set; }
        public Guid AssetId { get; set; }
        public string Ticket { get; set; }
    }

    public sealed class NativeMediaService : IService, IRequiresRequest
    {
        private static readonly SemaphoreSlim Streams = new SemaphoreSlim(4, 4);
        private readonly IUserManager users;
        private readonly IHttpResultFactory results;
        private readonly IAuthorizationContext authorization;
        private readonly ILibraryManager library;
        public IRequest Request { get; set; }
        public NativeMediaService(IUserManager users, IHttpResultFactory results, IAuthorizationContext authorization, ILibraryManager library)
        {
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.results = results ?? throw new ArgumentNullException(nameof(results));
            this.authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
            this.library = library ?? throw new ArgumentNullException(nameof(library));
        }
        public Task<object> Head(GetNativeMedia request) => Get(request);

        public async Task<object> Get(GetNativeMedia request)
        {
            if (Request == null) throw new UnauthorizedAccessException("An Emby request is required.");
            var settings = Authorize(request);
            long length;
            string contentType;
            using (var client = CreateClient(settings))
            {
                var assets = await new DirectPreview(client, settings.DirectAlbumIds)
                    .GetAssetsAsync(request.AlbumId, Request.CancellationToken).ConfigureAwait(false);
                var asset = assets.SingleOrDefault(item => item.Id == request.AssetId)
                    ?? throw new UnauthorizedAccessException("The asset is not in the selected album.");
                contentType = ContentType(asset);
                length = await client.GetOriginalLengthAsync(request.AssetId, Request.CancellationToken).ConfigureAwait(false);
            }
            var range = MediaByteRange.Parse(Request.Headers?["Range"], length);
            Request.Response.AddHeader("Cache-Control", "no-store");
            Request.Response.AddHeader("X-Content-Type-Options", "nosniff");
            return await results.GetStaticResult(Request, new StaticResultOptions
            {
                ContentType = contentType, ContentLength = length,
                SupportsRangeRequests = true, AllowPublicCache = false, AllowCacheTransform = false,
                IsHeadRequest = string.Equals(Request.Verb, "HEAD", StringComparison.OrdinalIgnoreCase),
                ContentFactory = async (callbackOffset, callbackLength, token) =>
                {
                    var current = Authorize(request);
                    var client = CreateClient(current);
                    var acquired = false;
                    var transferred = false;
                    try
                    {
                        acquired = await Streams.WaitAsync(0, token).ConfigureAwait(false);
                        if (!acquired) throw new InvalidOperationException("Too many native Immich streams are active.");
                        var assets = await new DirectPreview(client, current.DirectAlbumIds).GetAssetsAsync(request.AlbumId, token).ConfigureAwait(false);
                        if (!assets.Any(item => item.Id == request.AssetId))
                            throw new UnauthorizedAccessException("The asset is no longer in the selected album.");
                        var stream = await client.OpenOriginalRangeAsync(request.AssetId, range.Offset, range.Count, length, token).ConfigureAwait(false);
                        stream.Handlers = stream.Handlers.Concat(new IDisposable[] { client, new StreamLease() }).ToArray();
                        transferred = true;
                        return stream;
                    }
                    finally
                    {
                        if (!transferred) { client.Dispose(); if (acquired) Streams.Release(); }
                    }
                }
            }).ConfigureAwait(false);
        }

        private ImmichConfiguration Authorize(GetNativeMedia request)
        {
            var settings = Plugin.Instance.ReadSettings();
            NativeMediaTickets.RequireAlbum(settings, request.AlbumId);
            var user = NativeMediaTickets.Validate(settings, request.AlbumId, request.AssetId, request.Ticket, DateTimeOffset.UtcNow);
            ImmichChannel.RequireAdministrator(users, user);
            NativeAccess.RequireRestrictedChannel(users, library);
            if (!IsLoopbackTransport(Request))
            {
                var caller = authorization.GetAuthorizationInfo(Request);
                RequireRemoteOwner(user, caller?.UserId ?? 0);
                ImmichChannel.RequireAdministrator(users, caller.UserId);
            }
            return settings;
        }
        internal static bool IsLoopbackTransport(IRequest request)
        {
            var address = request.RemoteIp;
            if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
            return request.IsSocketConnectionLocal && address != null && IPAddress.IsLoopback(address);
        }
        internal static void RequireRemoteOwner(long owner, long caller)
        {
            if (caller <= 0 || caller != owner)
                throw new UnauthorizedAccessException("Remote native media requests require the ticket owner's authenticated Emby session.");
        }
        private static ImmichClient CreateClient(ImmichConfiguration settings) =>
            new ImmichClient(new Uri(settings.ServerUrl), settings.ApiKey, settings.AllowInsecureHttp);
        internal static string ContentType(ImmichAsset asset)
        {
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
            if (asset.Type == "VIDEO")
            {
                switch (extension)
                {
                    case ".mp4": case ".m4v": return "video/mp4";
                    case ".mov": return "video/quicktime";
                    case ".webm": return "video/webm";
                    case ".mkv": return "video/x-matroska";
                }
            }
            throw new InvalidDataException("This format is not supported by native Immich serving.");
        }
        private sealed class StreamLease : IDisposable
        {
            private int disposed;
            public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) Streams.Release(); }
        }
    }
}
