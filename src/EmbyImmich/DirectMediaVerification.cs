using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;

namespace EmbyImmich
{
    internal sealed class DirectMediaVerification
    {
        private readonly ILibraryManager library;
        private readonly IProviderManager providers;
        private readonly IImageProcessor images;
        private readonly IMediaSourceManager media;
        private readonly IItemRepository repository;
        private readonly IFileSystem fileSystem;
        private readonly DirectPhotoImageProvider photos;
        private readonly VideoThumbnailImages videoThumbnails;
        private readonly IUserManager users;

        internal DirectMediaVerification(ILibraryManager library, IUserManager users, IServerConfigurationManager configuration,
            IProviderManager providers, IImageProcessor images, IMediaSourceManager media, IItemRepository repository, IFileSystem fileSystem)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.providers = providers ?? throw new ArgumentNullException(nameof(providers));
            this.images = images ?? throw new ArgumentNullException(nameof(images));
            this.media = media ?? throw new ArgumentNullException(nameof(media));
            this.repository = repository ?? throw new ArgumentNullException(nameof(repository));
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            photos = new DirectPhotoImageProvider(library, users, configuration);
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            videoThumbnails = new VideoThumbnailImages(library, providers, fileSystem);
        }

        internal Task<string> FillVideoThumbnailsAsync(string albumsRoot, DirectAlbumMetadata album,
            ImmichClient client, CancellationToken token) =>
            videoThumbnails.FillDirectAsync(albumsRoot, album, client, users, () => Plugin.Instance.ReadSettings(), token);

        internal async Task<bool> CanRetainAsync(string albumsRoot, DirectAlbumMetadata album, CancellationToken token)
        {
            foreach (var asset in album.Assets)
            {
                token.ThrowIfCancellationRequested();
                var anchor = Path.Combine(albumsRoot, album.Id.ToString("D"), asset.Id.ToString("D") + DirectCatalog.AssetMetadataExtension);
                var item = library.GetItemById(library.GetNewItemId(anchor, asset.Type == "IMAGE" ? typeof(Photo) : typeof(Video)));
                if (item == null) return false;
                try
                {
                    if (asset.Type == "IMAGE")
                    {
                        var image = item.GetImageInfo(ImageType.Primary, 0);
                        if (image == null || !File.Exists(image.Path)) return false;
                        await VerifyPhotoAsync(item, images, token).ConfigureAwait(false);
                    }
                    else VerifyVideo(new MediaSourceInfo { Container = asset.Container, RunTimeTicks = asset.RunTimeTicks,
                        MediaStreams = asset.MediaStreams });
                }
                catch (InvalidDataException) { return false; }
            }
            return true;
        }

        internal async Task<string> VerifyAsync(string albumsRoot, IReadOnlyCollection<DirectAlbumMetadata> albums,
            User owner, Action<ExportProgress> progress, CancellationToken token)
        {
            var photoCount = 0;
            var videoCount = 0;
            var sampleCount = 0;
            var total = albums.Sum(album => album.Assets.Count);
            var directoryService = new DirectoryService(fileSystem);
            using (var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }))
            {
                foreach (var album in albums)
                {
                    var sampled = new HashSet<string>();
                    var directory = Path.Combine(albumsRoot, album.Id.ToString("D"));
                    foreach (var asset in album.Assets)
                    {
                        token.ThrowIfCancellationRequested();
                        var anchor = Path.Combine(directory, asset.Id.ToString("D") + DirectCatalog.AssetMetadataExtension);
                        var type = asset.Type == "IMAGE" ? typeof(Photo) : typeof(Video);
                        var item = library.GetItemById(library.GetNewItemId(anchor, type))
                            ?? throw new InvalidDataException("A Direct media verification item is missing.");
                        progress?.Invoke(new ExportProgress
                        {
                            Stage = "Verifying Direct media", Album = album.Name, Asset = asset.Name, Total = total,
                            Counts = new ManagedResult { Unchanged = photoCount + videoCount }
                        });
                        if (sampled.Add(asset.Type))
                        {
                            await VerifyHandoffAsync(http, asset.MediaUrl, token).ConfigureAwait(false);
                            sampleCount++;
                        }
                        if (item is Photo)
                        {
                            await CachePhotoIfMissingAsync(item, () => photos.ReadAsync(item, ImageType.Primary, token),
                                library, providers, directoryService, token).ConfigureAwait(false);
                            await VerifyPhotoAsync(item, images, token).ConfigureAwait(false);
                            photoCount++;
                        }
                        else if (item is Video video)
                        {
                            var sources = await media.GetPlayackMediaSources(video, owner, true, false, token).ConfigureAwait(false);
                            var source = SingleVideoSource(sources, asset.MediaUrl);
                            await media.AddMediaInfoWithProbe(source, false, false, token).ConfigureAwait(false);
                            VerifyVideo(source);
                            video.MediaStreams = source.MediaStreams;
                            video.RunTimeTicks = source.RunTimeTicks;
                            video.Container = source.Container;
                            var stream = source.MediaStreams.First(value => value.Type == MediaStreamType.Video);
                            video.Width = stream.Width ?? 0;
                            video.Height = stream.Height ?? 0;
                            repository.SaveMediaStreams(video.InternalId, source.MediaStreams, token);
                            library.UpdateItem(video, library.GetItemById(video.ParentId), ItemUpdateType.MetadataEdit);
                            asset.MediaStreams = source.MediaStreams;
                            asset.RunTimeTicks = source.RunTimeTicks;
                            asset.Container = source.Container;
                            videoCount++;
                        }
                        else throw new InvalidDataException("The Direct item is neither an Emby Photo nor Video.");
                    }
                }
            }
            var summary = photoCount + " decoded Emby photo previews; " + videoCount +
                " verified video probes; " + sampleCount + " sampled original handoffs (one per media type per album).";
            progress?.Invoke(new ExportProgress
            {
                Stage = summary, Total = total, Counts = new ManagedResult { Unchanged = photoCount + videoCount },
                MediaVerification = summary
            });
            return summary;
        }

        internal static async Task CachePhotoIfMissingAsync(BaseItem item, Func<Task<DynamicImageResponse>> read,
            ILibraryManager library, IProviderManager providers, IDirectoryService directoryService, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (HasCachedPhoto(item)) return;
            var response = await read().ConfigureAwait(false);
            using (response.Stream)
            {
                token.ThrowIfCancellationRequested();
                if (HasCachedPhoto(item)) return;
                await SavePhotoAsync(item, library.GetLibraryOptions(item), response, providers,
                    directoryService, token).ConfigureAwait(false);
                if (!HasCachedPhoto(item))
                    throw new InvalidDataException("Emby did not cache the Direct photo primary preview.");
                token.ThrowIfCancellationRequested();
                library.UpdateImages(item);
                var stored = library.GetItemList(new InternalItemsQuery
                {
                    ItemIds = new[] { item.InternalId }, GroupByPresentationUniqueKey = false
                }).OfType<Photo>().SingleOrDefault(value => value.InternalId == item.InternalId);
                if (stored == null || !HasCachedPhoto(stored))
                    throw new InvalidDataException("Emby did not persist the Direct photo primary preview in its photo index.");
                item.SetImage(stored.GetImageInfo(ImageType.Primary, 0), 0);
            }
        }

        private static bool HasCachedPhoto(BaseItem item)
        {
            var image = item.GetImageInfo(ImageType.Primary, 0);
            if (image == null || string.IsNullOrWhiteSpace(image.Path)) return false;
            Uri uri;
            if (Uri.TryCreate(image.Path, UriKind.Absolute, out uri) && !uri.IsFile) return false;
            try
            {
                return (File.GetAttributes(uri != null && uri.IsFile ? uri.LocalPath : image.Path) &
                    FileAttributes.Directory) == 0;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        internal static Task SavePhotoAsync(BaseItem item, MediaBrowser.Model.Configuration.LibraryOptions options,
            DynamicImageResponse response, IProviderManager providers, IDirectoryService directoryService, CancellationToken token)
        {
            if (options == null) throw new InvalidOperationException("Emby did not resolve the image's library options.");
            if (response?.Stream == null) throw new InvalidDataException("Immich did not return a preview image stream.");
            return providers.SaveImage(item, options, response.Stream,
                ("image/" + (response.Format == MediaBrowser.Model.Drawing.ImageFormat.Jpg ? "jpeg" :
                    response.Format.ToString().ToLowerInvariant())).AsMemory(),
                ImageType.Primary, 0, Array.Empty<long>(), directoryService, true, token);
        }

        internal static void VerifyPhoto(BaseItem item, IImageProcessor images)
        {
            var image = item.GetImageInfo(ImageType.Primary, 0);
            Uri uri;
            if (image == null || string.IsNullOrWhiteSpace(image.Path) ||
                Uri.TryCreate(image.Path, UriKind.Absolute, out uri) && !uri.IsFile)
                throw new InvalidDataException("Emby did not cache the Direct photo primary preview.");
            var size = images.GetImageSize(image.Path);
            if (size.Width <= 0 || size.Height <= 0)
                throw new InvalidDataException("Emby could not decode the Direct photo preview.");
        }

        internal static async Task VerifyPhotoAsync(BaseItem item, IImageProcessor images, CancellationToken token)
        {
            VerifyPhoto(item, images);
            using (var output = new MemoryStream())
            {
                await images.ProcessImage(new ImageProcessingOptions
                {
                    Item = item, ItemId = item.InternalId, Image = item.GetImageInfo(ImageType.Primary, 0), ImageIndex = 0,
                    MaxWidth = 512, MaxHeight = 512, Quality = 85, RequiresAutoOrientation = true,
                    Enhancers = Array.Empty<IImageEnhancer>(),
                    SupportedOutputFormats = new[] { MediaBrowser.Model.Drawing.ImageFormat.Jpg }
                }, output, token).ConfigureAwait(false);
                if (output.Length < 3 || output.Length > 16 * 1024 * 1024)
                    throw new InvalidDataException("Emby did not render a bounded Direct photo preview.");
                output.Position = 0;
                if (output.ReadByte() != 255 || output.ReadByte() != 216 || output.ReadByte() != 255)
                    throw new InvalidDataException("Emby did not render the Direct photo as a JPEG image.");
            }
        }

        internal static MediaSourceInfo SingleVideoSource(List<MediaSourceInfo> sources, string path)
        {
            if (sources == null || sources.Count != 1 || sources[0].Path != path ||
                sources[0].Protocol != MediaBrowser.Model.MediaInfo.MediaProtocol.Http || !sources[0].IsRemote ||
                !sources[0].SupportsDirectStream || !sources[0].SupportsTranscoding)
                throw new InvalidDataException("Direct video requires one native Emby HTTP media source with server streaming and transcoding.");
            var uri = new Uri(sources[0].Path, UriKind.Absolute);
            if (!uri.IsLoopback)
                throw new InvalidDataException("The native Direct video source must use the server loopback handoff.");
            return sources[0];
        }

        internal static void VerifyVideo(MediaSourceInfo source)
        {
            if (string.IsNullOrWhiteSpace(source.Container) || !source.RunTimeTicks.HasValue || source.RunTimeTicks.Value <= 0 ||
                source.MediaStreams == null || !source.MediaStreams.Any(stream => stream.Type == MediaStreamType.Video &&
                    !string.IsNullOrWhiteSpace(stream.Codec) && stream.Width > 0 && stream.Height > 0))
                throw new InvalidDataException("Emby could not probe a playable Direct video stream and duration.");
        }

        internal static async Task VerifyHandoffAsync(HttpClient http, string url, CancellationToken token)
        {
            var uri = new Uri(url, UriKind.Absolute);
            if (!uri.IsLoopback || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new UnauthorizedAccessException("Direct verification may only contact the server loopback handoff.");
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    var range = response.Content.Headers.ContentRange;
                    if (response.StatusCode != HttpStatusCode.PartialContent || range == null || range.Unit != "bytes" ||
                        range.From != 0 || range.To != 0 || !range.Length.HasValue || range.Length.Value <= 0 ||
                        response.Content.Headers.ContentLength != 1)
                        throw new InvalidDataException("The Direct original handoff did not return a valid one-byte range (HTTP " +
                            (int)response.StatusCode + ").");
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        var bytes = new byte[2];
                        if (await input.ReadAsync(bytes, 0, 1, token).ConfigureAwait(false) != 1 ||
                            await input.ReadAsync(bytes, 1, 1, token).ConfigureAwait(false) != 0)
                            throw new InvalidDataException("The Direct original handoff returned an incomplete or excessive range.");
                    }
                }
            }
        }
    }
}
