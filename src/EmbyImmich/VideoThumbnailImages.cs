using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;

namespace EmbyImmich
{
    internal sealed class VideoThumbnailImages
    {
        private readonly ILibraryManager library;
        private readonly IProviderManager providers;
        private readonly IFileSystem fileSystem;

        internal VideoThumbnailImages(ILibraryManager library, IProviderManager providers, IFileSystem fileSystem)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.providers = providers ?? throw new ArgumentNullException(nameof(providers));
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        }

        internal async Task<string> FillDirectAsync(string albumsRoot, DirectAlbumMetadata album, ImmichClient client,
            IUserManager users, Func<ImmichConfiguration> settings, CancellationToken token)
        {
            var result = new Result();
            foreach (var asset in album.Assets.Where(value => value.Type == "VIDEO"))
            {
                token.ThrowIfCancellationRequested();
                var anchor = Path.Combine(albumsRoot, album.Id.ToString("D"),
                    asset.Id.ToString("D") + DirectCatalog.AssetMetadataExtension);
                var item = library.GetItemById(library.GetNewItemId(anchor, typeof(Video))) as Video
                    ?? throw new InvalidDataException("A Direct video thumbnail item is missing.");
                var context = DirectMediaContext.Read(item, library, albumsRoot)
                    ?? throw new UnauthorizedAccessException("The video is not part of the Direct catalog.");
                if (context.Album != album.Id || context.Asset != asset.Id)
                    throw new UnauthorizedAccessException("The Direct video thumbnail identity changed.");
                void Authorize()
                {
                    if (context.Authorize(settings(), users, library) != album.Owner)
                        throw new UnauthorizedAccessException("The Direct video thumbnail owner changed.");
                }
                await FillAsync(item, asset.Id, client, Authorize, result, token,
                    cancellation => RequireVideoMembershipAsync(client, album.Id, asset.Id,
                        settings().DirectAlbumIds, cancellation)).ConfigureAwait(false);
            }
            return result.Summary;
        }

        internal async Task<string> FillExportAsync(ManagedExport managed, ImmichClient client, string outputRoot,
            IReadOnlyCollection<Guid> selected, bool normalized, User owner, Action authorize, CancellationToken token)
        {
            var result = new Result();
            authorize();
            var sources = await managed.VideoThumbnailSourcesAsync(selected, normalized,
                (id, reason) => result.Unavailable(id, reason), token).ConfigureAwait(false);
            var albumsPath = Path.Combine(Path.GetFullPath(outputRoot), "albums");
            var physical = library.GetItemById(library.GetNewItemId(albumsPath, typeof(Folder))) as Folder
                ?? throw new InvalidOperationException("The Export album directory is not indexed.");
            var videos = library.GetItemList(new InternalItemsQuery
            {
                User = owner, Parent = physical, Recursive = true, GroupByPresentationUniqueKey = false
            }).OfType<Video>().ToArray();
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                var item = videos.SingleOrDefault(value => SamePath(value.Path, source.Key));
                if (item == null)
                {
                    result.Unavailable(source.Value.AssetId, "the managed video is not visible in Emby's index");
                    continue;
                }
                await FillAsync(item, source.Value.AssetId, client, authorize, result, token,
                    cancellation => RequireVideoMembershipAsync(client, source.Value.AlbumId, source.Value.AssetId,
                        string.Join(",", selected), cancellation)).ConfigureAwait(false);
            }
            return result.Summary;
        }

        internal async Task FillAsync(Video item, Guid asset, ImmichClient client, Action authorize,
            Result result, CancellationToken token, Func<CancellationToken, Task> requireMembership = null)
        {
            token.ThrowIfCancellationRequested();
            authorize();
            // Any registered Primary image may be administrator-supplied; never replace it.
            if (await PreserveExistingAsync(item, asset, authorize, result, token, requireMembership).ConfigureAwait(false)) return;
            ImmichPreviewImage preview;
            try
            {
                if (requireMembership != null) await requireMembership(token).ConfigureAwait(false);
                preview = await client.GetPreviewImageAsync(asset, token).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                result.Unavailable(asset, "Immich thumbnail request failed; check asset.view permission, album access and connectivity");
                return;
            }
            catch (InvalidDataException)
            {
                result.Unavailable(asset, "Immich returned an invalid or incomplete thumbnail");
                return;
            }
            catch (IOException)
            {
                result.Unavailable(asset, "Immich returned an invalid or incomplete thumbnail");
                return;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                result.Unavailable(asset, "Immich thumbnail request timed out");
                return;
            }
            using (preview.Stream)
            {
                token.ThrowIfCancellationRequested();
                authorize();
                if (await PreserveExistingAsync(item, asset, authorize, result, token, requireMembership).ConfigureAwait(false)) return;
                var options = library.GetLibraryOptions(item);
                if (options == null)
                {
                    result.Unavailable(asset, "Emby did not resolve the video's library options");
                    return;
                }
                try
                {
                    if (requireMembership != null) await requireMembership(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    authorize();
                    if (await PreserveExistingAsync(item, asset, authorize, result, token, requireMembership).ConfigureAwait(false)) return;
                    if (PreserveStoredImage(item, result)) return;
                    await DirectMediaVerification.SavePhotoAsync(item, options,
                        new DynamicImageResponse { Stream = preview.Stream, Format = preview.Format },
                        providers, new DirectoryService(fileSystem), token).ConfigureAwait(false);
                    var cached = item.GetImageInfo(ImageType.Primary, 0);
                    if (cached == null || !File.Exists(cached.Path))
                    {
                        result.Unavailable(asset, "Emby did not register a cached Primary image");
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    authorize();
                    library.UpdateImages(item);
                    // SaveImage updates the supplied object; verify a fresh native index result as well.
                    var image = ReadStoredImage(item);
                    if (image == null || !SamePath(image.Path, cached.Path) || !File.Exists(image.Path))
                    {
                        result.Unavailable(asset, "Emby did not persist a cached Primary image in its video index");
                        return;
                    }
                    result.Registered++;
                }
                catch (IOException)
                {
                    result.Unavailable(asset, "Emby could not cache the video thumbnail; check cache permissions and free space");
                }
                catch (InvalidDataException)
                {
                    result.Unavailable(asset, "Emby could not decode or register the video thumbnail");
                }
                catch (ArgumentException)
                {
                    result.Unavailable(asset, "Emby rejected the video thumbnail image");
                }
                catch (NotSupportedException)
                {
                    result.Unavailable(asset, "Emby does not support this video thumbnail image");
                }
                catch (HttpRequestException)
                {
                    result.Unavailable(asset, "thumbnail access or saving failed; check Immich access and Emby's image cache");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    result.Unavailable(asset, "video thumbnail saving timed out");
                }
            }
        }

        private async Task<bool> PreserveExistingAsync(Video item, Guid asset, Action authorize, Result result,
            CancellationToken token, Func<CancellationToken, Task> requireMembership)
        {
            if (item.GetImageInfo(ImageType.Primary, 0) == null) return false;
            try
            {
                if (requireMembership != null) await requireMembership(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                authorize();
                if (PreserveStoredImage(item, result)) return true;
                // Recover cache-only artwork without downloading over a potentially custom image.
                var existing = item.GetImageInfo(ImageType.Primary, 0);
                if (existing == null) return false;
                if (!File.Exists(existing.Path))
                {
                    result.Unavailable(asset, "the existing in-memory Primary image has no persisted metadata or local cache");
                    return true;
                }
                library.UpdateImages(item);
                var stored = ReadStoredImage(item);
                if (stored != null && SamePath(stored.Path, existing.Path) && File.Exists(stored.Path)) result.Preserved++;
                else result.Unavailable(asset, "Emby did not persist the existing cached Primary image");
            }
            catch (IOException) { result.Unavailable(asset, "Emby could not persist existing video artwork; check image-cache permissions and free space"); }
            catch (InvalidDataException) { result.Unavailable(asset, "Emby rejected existing video artwork metadata"); }
            catch (ArgumentException) { result.Unavailable(asset, "Emby rejected existing video artwork metadata"); }
            catch (NotSupportedException) { result.Unavailable(asset, "Emby does not support existing video artwork metadata"); }
            catch (HttpRequestException) { result.Unavailable(asset, "existing video artwork access could not be rechecked"); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { result.Unavailable(asset, "existing video artwork access timed out"); }
            return true;
        }

        private bool PreserveStoredImage(Video item, Result result)
        {
            var stored = ReadStoredImage(item);
            if (stored == null) return false;
            item.SetImage(stored, 0);
            result.Preserved++;
            return true;
        }

        private ItemImageInfo ReadStoredImage(Video item) =>
            library.GetItemList(new InternalItemsQuery
            {
                ItemIds = new[] { item.InternalId }, GroupByPresentationUniqueKey = false
            }).OfType<Video>().SingleOrDefault(value => value.InternalId == item.InternalId)?.GetImageInfo(ImageType.Primary, 0);

        private static async Task RequireVideoMembershipAsync(ImmichClient client, Guid album, Guid asset,
            string selected, CancellationToken token)
        {
            var assets = await new DirectPreview(client, selected).GetAssetsAsync(album, token).ConfigureAwait(false);
            if (!assets.Any(value => value.Id == asset && value.Type == "VIDEO"))
                throw new UnauthorizedAccessException("The video is no longer a member of the selected album.");
        }

        private static bool SamePath(string first, string second) =>
            string.Equals(first, second, Path.DirectorySeparatorChar == '\\' ?
                StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        internal sealed class Result
        {
            internal int Registered { get; set; }
            internal int Preserved { get; set; }
            private int unavailable;
            private readonly List<string> warnings = new List<string>();
            internal void Unavailable(Guid asset, string reason)
            {
                unavailable++;
                if (warnings.Count < 5) warnings.Add(asset.ToString("D") + ": " + reason + ".");
            }
            internal string Summary => Registered + " video thumbnails registered; " + Preserved +
                " existing Primary images preserved; " + unavailable + " video thumbnails unavailable." +
                (unavailable == 0 ? "" : " Video import/playback is unchanged; refresh retries missing artwork.\n" +
                    string.Join("\n", warnings) + (unavailable > warnings.Count ? "\nAdditional thumbnail warnings omitted." : ""));
        }
    }
}
