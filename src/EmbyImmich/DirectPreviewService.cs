using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyImmich
{
    [Route("/EmbyImmich/Preview/{AlbumId}/Assets", "GET")]
    [Authenticated(Roles = "Admin")]
    public sealed class GetPreviewAssets
    {
        public Guid AlbumId { get; set; }
    }

    [Route("/EmbyImmich/Preview/{AlbumId}/Assets/{AssetId}", "GET")]
    [Authenticated(Roles = "Admin")]
    public sealed class GetPreviewMedia
    {
        public Guid AlbumId { get; set; }
        public Guid AssetId { get; set; }
    }

    public sealed class DirectPreviewService : IService, IRequiresRequest
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(2, 2);
        private readonly IHttpResultFactory resultFactory;
        public IRequest Request { get; set; }

        public DirectPreviewService(IHttpResultFactory resultFactory)
        {
            this.resultFactory = resultFactory ?? throw new ArgumentNullException(nameof(resultFactory));
        }

        public async Task<object> Get(GetPreviewAssets request)
        {
            EnsureAdmin();
            Request.Response.AddHeader("Cache-Control", "no-store");
            var settings = Plugin.Instance.ReadSettings();
            if (settings.DisableAdminPreview) throw new InvalidOperationException("Administrator preview is disabled.");
            using (var client = CreateClient(settings))
                return await new DirectPreview(client, settings.DirectAlbumIds).GetAssetsAsync(request.AlbumId, Request.CancellationToken).ConfigureAwait(false);
        }

        public async Task<object> Get(GetPreviewMedia request)
        {
            EnsureAdmin();
            if (!await Gate.WaitAsync(0, Request.CancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Too many direct previews are being loaded.");
            try
            {
                var settings = Plugin.Instance.ReadSettings();
                if (settings.DisableAdminPreview) throw new InvalidOperationException("Administrator preview is disabled.");
                using (var client = CreateClient(settings))
                {
                    var media = await new DirectPreview(client, settings.DirectAlbumIds)
                        .GetMediaAsync(request.AlbumId, request.AssetId, Request.CancellationToken).ConfigureAwait(false);
                    var current = Plugin.Instance.ReadSettings();
                    if (current.DisableAdminPreview || !string.Equals(settings.ServerUrl, current.ServerUrl, StringComparison.Ordinal) ||
                        !string.Equals(settings.ApiKey, current.ApiKey, StringComparison.Ordinal) ||
                        settings.AllowInsecureHttp != current.AllowInsecureHttp ||
                        !string.Equals(settings.DirectAlbumIds, current.DirectAlbumIds, StringComparison.Ordinal))
                        throw new InvalidOperationException("Direct preview settings changed; reload the album.");
                    Request.Response.AddHeader("Cache-Control", "no-store");
                    Request.Response.AddHeader("X-Content-Type-Options", "nosniff");
                    return resultFactory.GetResult(Request, new MemoryStream(media.Bytes, false), media.ContentType, null);
                }
            }
            finally { Gate.Release(); }
        }

        private void EnsureAdmin()
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
        }

        private static ImmichClient CreateClient(ImmichConfiguration settings)
        {
            Uri server;
            if (!Uri.TryCreate(settings.ServerUrl, UriKind.Absolute, out server))
                throw new ArgumentException("Specify an absolute Immich server URL.");
            return new ImmichClient(server, settings.ApiKey, settings.AllowInsecureHttp);
        }
    }
}
