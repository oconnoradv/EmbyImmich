using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyImmich
{
    internal sealed class DirectPreview
    {
        internal const int MaximumBytes = 32 * 1024 * 1024;
        private readonly ImmichClient client;
        private readonly IReadOnlyCollection<Guid> selected;

        internal DirectPreview(ImmichClient client, string selectedIds)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            selected = string.IsNullOrWhiteSpace(selectedIds)
                ? Array.Empty<Guid>() : ImmichService.ParseAlbumIds(selectedIds);
        }

        internal async Task<IReadOnlyList<ImmichAsset>> GetAssetsAsync(Guid albumId, CancellationToken token)
        {
            if (!selected.Contains(albumId))
                throw new UnauthorizedAccessException("This album is not selected for direct preview.");
            var albums = await client.GetAlbumsAsync(token).ConfigureAwait(false);
            var album = albums.SingleOrDefault(item => item.Id == albumId)
                ?? throw new InvalidOperationException("The selected Immich album is unavailable.");
            return await client.GetAlbumAssetsAsync(album, token).ConfigureAwait(false);
        }

        internal async Task<PreviewMedia> GetMediaAsync(Guid albumId, Guid assetId, CancellationToken token)
        {
            var assets = await GetAssetsAsync(albumId, token).ConfigureAwait(false);
            var asset = assets.SingleOrDefault(item => item.Id == assetId)
                ?? throw new UnauthorizedAccessException("This asset is not in the selected album.");
            var contentType = ContentType(asset);
            using (var buffer = new MemoryStream())
            {
                await client.CopyOriginalAsync(assetId, buffer, MaximumBytes, token).ConfigureAwait(false);
                return new PreviewMedia(buffer.ToArray(), contentType);
            }
        }

        private static string ContentType(ImmichAsset asset)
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
                }
            }
            else if (asset.Type == "VIDEO")
            {
                switch (extension)
                {
                    case ".mp4": case ".m4v": return "video/mp4";
                    case ".webm": return "video/webm";
                    case ".mov": return "video/quicktime";
                }
            }
            throw new InvalidDataException("This format is not supported by the direct preview.");
        }
    }

    internal sealed class PreviewMedia
    {
        internal PreviewMedia(byte[] bytes, string contentType)
        {
            Bytes = bytes;
            ContentType = contentType;
        }
        internal byte[] Bytes { get; }
        internal string ContentType { get; }
    }
}
