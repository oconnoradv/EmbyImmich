using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;

namespace EmbyImmich
{
    public sealed class DirectMediaSourceProvider : IMediaSourceProvider
    {
        private readonly ILibraryManager library;
        private readonly IUserManager users;
        private readonly string albumsRoot;
        private readonly Func<ImmichConfiguration> settings;

        public DirectMediaSourceProvider(ILibraryManager library, IUserManager users,
            IServerConfigurationManager configuration)
            : this(library, users, Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums"),
                () => Plugin.Instance.ReadSettings()) { }

        internal DirectMediaSourceProvider(ILibraryManager library, IUserManager users, string albumsRoot,
            Func<ImmichConfiguration> settings)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.albumsRoot = Path.GetFullPath(albumsRoot);
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        public Task<List<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!(item is Video)) return Task.FromResult(new List<MediaSourceInfo>());
            var context = DirectMediaContext.Read(item, library, albumsRoot);
            if (context != null) context.Authorize(settings(), users, library);
            // Native Video supplies Emby's sole source; this provider only rechecks access.
            return Task.FromResult(new List<MediaSourceInfo>());
        }

        public Task<ILiveStream> OpenMediaSource(string openToken, string liveStreamId,
            List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Direct originals use the range-capable loopback media handoff.");
    }

    internal sealed class DirectMediaContext
    {
        internal Guid Album { get; private set; }
        internal Guid Asset { get; private set; }
        private string albumsRoot;
        private string reference;

        internal static DirectMediaContext Read(BaseItem item, ILibraryManager library, string albumsRoot)
        {
            if (!(item is Photo) && !(item is Video)) return null;
            var parent = library.GetItemById(item.ParentId) as Folder;
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (parent == null || string.IsNullOrWhiteSpace(parent.Path) ||
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(parent.Path)), albumsRoot, comparison))
                return null;
            Guid album;
            if (!Guid.TryParse(Path.GetFileName(parent.Path), out album))
                throw new InvalidDataException("Invalid Direct album catalog identity.");
            var uri = new Uri(item.Path, UriKind.Absolute);
            var name = Path.GetFileName(uri.AbsolutePath);
            Guid asset;
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(name), out asset) ||
                !DirectMediaReferences.IsMediaUrlFor(item.Path, album, asset, Path.GetExtension(name)))
                throw new UnauthorizedAccessException("Invalid Direct media handoff.");
            var reference = Uri.UnescapeDataString(uri.Query.Substring("?Reference=".Length));
            return new DirectMediaContext { Album = album, Asset = asset, albumsRoot = Path.GetFullPath(albumsRoot), reference = reference };
        }

        internal long Authorize(ImmichConfiguration current, IUserManager users, ILibraryManager library)
        {
            var owner = DirectMediaReferences.Validate(current, Album, Asset, reference);
            DirectCatalog.RequireAdministrator(users, owner);
            DirectCatalog.RequirePublishedLibrary(library, current.DirectLibraryName, albumsRoot, current.OutputRoot);
            return owner;
        }
    }
}
