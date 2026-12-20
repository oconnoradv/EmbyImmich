using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace EmbyImmich
{
    public sealed class DirectPhotoImageProvider : IDynamicImageProvider
    {
        private static readonly SemaphoreSlim Downloads = new SemaphoreSlim(4, 4);
        private readonly ILibraryManager library;
        private readonly IUserManager users;
        private readonly string albumsRoot;
        private readonly Func<ImmichConfiguration> settings;
        private readonly Func<ImmichConfiguration, ImmichClient> clientFactory;

        public DirectPhotoImageProvider(ILibraryManager library, IUserManager users, IServerConfigurationManager configuration)
            : this(library, users, Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums"),
                () => Plugin.Instance.ReadSettings(),
                current => new ImmichClient(new Uri(current.ServerUrl), current.ApiKey, current.AllowInsecureHttp)) { }

        internal DirectPhotoImageProvider(ILibraryManager library, IUserManager users, string albumsRoot,
            Func<ImmichConfiguration> settings, Func<ImmichConfiguration, ImmichClient> clientFactory)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.albumsRoot = Path.GetFullPath(albumsRoot);
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            this.clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        }

        public string Name => "Immich Direct photo previews";
        public bool Supports(BaseItem item) => item is Photo && DirectMediaContext.Read(item, library, albumsRoot) != null;
        public ImageType[] GetSupportedImages(BaseItem item) => Supports(item) ? new[] { ImageType.Primary } : Array.Empty<ImageType>();

        public Task<DynamicImageResponse> GetImage(BaseMetadataResult metadata, ImageType type, CancellationToken token)
        {
            if (metadata == null) throw new ArgumentNullException(nameof(metadata));
            return ReadAsync(metadata.BaseItem, type, token);
        }

        internal async Task<DynamicImageResponse> ReadAsync(BaseItem item, ImageType type, CancellationToken token)
        {
            if (!(item is Photo) || type != ImageType.Primary)
                throw new NotSupportedException("Immich Direct supplies only photo primary previews.");
            var context = DirectMediaContext.Read(item, library, albumsRoot)
                ?? throw new UnauthorizedAccessException("The photo is not part of the Direct catalog.");
            var current = settings();
            var owner = context.Authorize(current, users, library);
            await Downloads.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using (var client = clientFactory(current))
                {
                    var asset = await DirectMediaService.FindAssetAsync(client, current, context.Album, context.Asset, token)
                        .ConfigureAwait(false);
                    if (asset.Type != "IMAGE") throw new InvalidDataException("The Direct photo changed media type; refresh its catalog.");
                    var preview = await client.GetPreviewImageAsync(context.Asset, token).ConfigureAwait(false);
                    try
                    {
                        if (context.Authorize(settings(), users, library) != owner)
                            throw new UnauthorizedAccessException("The Direct photo owner changed.");
                        return new DynamicImageResponse { Stream = preview.Stream, Format = preview.Format };
                    }
                    catch { preview.Stream.Dispose(); throw; }
                }
            }
            finally { Downloads.Release(); }
        }
    }
}
