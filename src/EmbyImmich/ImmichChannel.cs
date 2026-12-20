using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace EmbyImmich
{
    public sealed class ImmichChannel
    {
        private readonly IUserManager users;
        private readonly ILibraryManager library;
        private readonly Func<ImmichConfiguration> settingsProvider;
        private readonly Func<ImmichConfiguration, ImmichClient> clientFactory;
        public ImmichChannel(IUserManager users, ILibraryManager library) : this(users, library, () => Plugin.Instance.ReadSettings(),
            settings => new ImmichClient(new Uri(settings.ServerUrl), settings.ApiKey, settings.AllowInsecureHttp)) { }
        internal ImmichChannel(IUserManager users, ILibraryManager library, Func<ImmichConfiguration> settingsProvider,
            Func<ImmichConfiguration, ImmichClient> clientFactory)
        {
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.settingsProvider = settingsProvider ?? throw new ArgumentNullException(nameof(settingsProvider));
            this.clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        }
        public string Name => "Immich direct";
        public string Description => "Experimental administrator-only direct Immich albums. No exported originals required.";
        public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
        public ChannelFeatures Features => new ChannelFeatures
        {
            ShowRootFoldersAtTopLevel = false,
            LibraryOptions = new LibraryOptions { ContentType = "", EnablePhotos = true, CollapseSingleItemFolders = false }
        };
        public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();
        public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken token) =>
            throw new NotSupportedException("The native Immich channel has no artwork.");

        public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            var settings = settingsProvider();
            if (!settings.EnableNativeDirect) return new ChannelItemResult { Items = new List<ChannelItemInfo>(), TotalRecordCount = 0 };
            var user = query.UserId == 0 ? NativeRefreshContext.Administrator : query.UserId;
            RequireAdministrator(users, user);
            NativeAccess.RequireRestrictedChannel(users, library);
            var baseUrl = NativeMediaTickets.ValidateBaseUrl(settings.EmbyPublicUrl);
            using (var client = clientFactory(settings))
            {
                List<ChannelItemInfo> items;
                if (string.IsNullOrEmpty(query.FolderId))
                {
                    var selected = string.IsNullOrWhiteSpace(settings.DirectAlbumIds) ?
                        Array.Empty<Guid>() : ImmichService.ParseAlbumIds(settings.DirectAlbumIds);
                    var albums = await client.GetAlbumsAsync(cancellationToken).ConfigureAwait(false);
                    if (selected.Any(id => !albums.Any(album => album.Id == id)))
                        throw new InvalidOperationException("A selected direct Immich album is unavailable.");
                    items = albums.Where(album => selected.Contains(album.Id)).Select(album => new ChannelItemInfo
                    {
                        Id = album.Id.ToString("D"), Name = album.Name, Type = ChannelItemType.Folder,
                        FolderType = ChannelFolderType.Container, ForceUpdate = true
                    }).ToList();
                }
                else
                {
                    Guid album;
                    if (!Guid.TryParse(query.FolderId, out album)) throw new ArgumentException("Invalid Immich album ID.");
                    NativeMediaTickets.RequireAlbum(settings, album);
                    var assets = await new DirectPreview(client, settings.DirectAlbumIds).GetAssetsAsync(album, cancellationToken).ConfigureAwait(false);
                    items = assets.Select(asset => Item(settings, baseUrl, user, album, asset)).ToList();
                    NativeRefreshContext.AlbumRead(album);
                }
                if (query.SortBy.HasValue) items = items.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
                if (query.SortDescending) items.Reverse();
                if (query.StartIndex < 0 || query.Limit < 0) throw new ArgumentException("Invalid paging request.");
                return new ChannelItemResult
                {
                    TotalRecordCount = items.Count,
                    Items = items.Skip(query.StartIndex ?? 0).Take(query.Limit ?? items.Count).ToList()
                };
            }
        }

        internal static void RequireAdministrator(IUserManager users, long id)
        {
            var user = id > 0 ? users.GetUserById(id) : null;
            if (user == null) throw new UnauthorizedAccessException("An identified Emby administrator is required for native Immich browsing.");
            var policy = users.GetUserPolicy(user);
            if (policy == null || !policy.IsAdministrator || policy.IsDisabled || !policy.EnableMediaPlayback)
                throw new UnauthorizedAccessException("Native Immich serving is currently restricted to active administrators with media playback enabled.");
        }

        private static ChannelItemInfo Item(ImmichConfiguration settings, Uri baseUrl, long user, Guid album, ImmichAsset asset)
        {
            var ticket = NativeMediaTickets.Issue(settings, user, album, asset.Id, DateTimeOffset.UtcNow);
            var path = new Uri(baseUrl, "EmbyImmich/Native/" + album + "/" + asset.Id + "?Ticket=" + Uri.EscapeDataString(ticket)).AbsoluteUri;
            return new ChannelItemInfo
            {
                Id = album + ":" + asset.Id, Name = asset.OriginalFileName, Type = ChannelItemType.Media,
                MediaType = asset.Type == "IMAGE" ? ChannelMediaType.Photo : ChannelMediaType.Video,
                ContentType = ChannelMediaContentType.Clip, ForceUpdate = true,
                ImageUrl = asset.Type == "IMAGE" ? path : null,
                MediaSources = new List<MediaSourceInfo>
                {
                    new MediaSourceInfo
                    {
                        Id = asset.Id.ToString("D"), Path = path, Protocol = MediaProtocol.Http,
                        IsRemote = true, Container = Path.GetExtension(asset.OriginalFileName).TrimStart('.').ToLowerInvariant(),
                        SupportsDirectPlay = false, SupportsDirectStream = true, SupportsTranscoding = asset.Type == "VIDEO"
                    }
                }
            };
        }
    }
}
