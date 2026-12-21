using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Services;

namespace EmbyImmich.ChannelProbe
{
    public sealed class ProbePlugin : BasePlugin<BasePluginConfiguration>
    {
        public ProbePlugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) { }
        public override Guid Id => new Guid("5a9eeab6-5a92-4ec1-9c31-3742539810a7");
        public override string Name => "Immich synthetic channel probe";
        public override string Description => "Disposable synthetic data only; not an Immich library.";
    }

    public sealed class ProbeChannel : IChannel, IHasChannelFeatures
    {
        private readonly IUserManager users;
        private readonly IServerApplicationHost host;
        private readonly ILogger logger;

        public ProbeChannel(IUserManager users, IServerApplicationHost host, ILogManager logs)
        {
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            logger = (logs ?? throw new ArgumentNullException(nameof(logs))).GetLogger("Immich synthetic probe");
        }

        public string Name => "Immich synthetic probe";
        public string Description => "Synthetic test data only. This does not contain Immich content.";
        public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
        public ChannelFeatures Features => new ChannelFeatures
        {
            ShowRootFoldersAtTopLevel = false,
            LibraryOptions = new LibraryOptions { ContentType = "", EnablePhotos = true, CollapseSingleItemFolders = false }
        };

        public IEnumerable<ImageType> GetSupportedChannelImages() => new[] { ImageType.Primary };
        public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (type != ImageType.Primary) throw new ArgumentException("Unsupported image type.", nameof(type));
            return Task.FromResult(new DynamicImageResponse { Format = ImageFormat.Png, Stream = ProbeImage.Open() });
        }

        public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken token)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            token.ThrowIfCancellationRequested();
            if (query.StartIndex < 0 || query.Limit < 0) throw new ArgumentException("Invalid paging request.");
            var user = query.UserId > 0 ? users.GetUserById(query.UserId) : null;
            var policy = user == null ? null : users.GetUserPolicy(user);
            logger.Info("Probe callback: folder={0}, identity={1}",
                string.IsNullOrEmpty(query.FolderId) ? "root" :
                    query.FolderId == "direct" || query.FolderId == "export" ? query.FolderId : "unknown",
                policy == null ? "missing" : policy.IsDisabled ? "disabled" :
                    policy.IsAdministrator ? "administrator" : "viewer");
            var importingSyntheticData = query.UserId == 0 && ProbeImportScope.IsActive;
            if (!importingSyntheticData && (policy == null || policy.IsDisabled))
                return Task.FromResult(Result(new List<ChannelItemInfo>()));
            var showSyntheticExport = importingSyntheticData || policy.IsAdministrator;

            var items = new List<ChannelItemInfo>();
            if (string.IsNullOrEmpty(query.FolderId))
            {
                items.Add(Folder("direct", "Synthetic Direct"));
                if (showSyntheticExport) items.Add(Folder("export", "Synthetic Export - administrators only"));
            }
            else if (query.FolderId == "direct" || (query.FolderId == "export" && showSyntheticExport))
            {
                var baseUrl = host.GetLocalHostApiUrl();
                if (string.IsNullOrWhiteSpace(baseUrl) ||
                    !Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var server))
                    throw new InvalidOperationException("The server's local API URL is unavailable.");
                var url = new Uri(server, "EmbyImmichChannelProbe/Image").AbsoluteUri;
                for (var index = 1; index <= 2; index++)
                    items.Add(new ChannelItemInfo
                    {
                        Id = query.FolderId + "-photo-" + index,
                        Name = "Synthetic photo " + index,
                        Type = ChannelItemType.Media,
                        MediaType = ChannelMediaType.Photo,
                        ContentType = ChannelMediaContentType.Clip,
                        ImageUrl = url,
                        ForceUpdate = true,
                        MediaSources = new List<MediaSourceInfo>
                        {
                            new MediaSourceInfo
                            {
                                Id = query.FolderId + "-photo-" + index,
                                Path = url,
                                Protocol = MediaProtocol.Http,
                                Container = "png",
                                SupportsDirectPlay = false,
                                SupportsDirectStream = true
                            }
                        }
                    });
            }
            else throw new UnauthorizedAccessException("Unknown or unavailable synthetic folder.");
            var total = items.Count;
            items = items.Skip(query.StartIndex ?? 0).Take(query.Limit ?? total).ToList();
            return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = total });
        }

        private static ChannelItemInfo Folder(string id, string name) => new ChannelItemInfo
        {
            Id = id, Name = name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container,
            ForceUpdate = true
        };

        private static ChannelItemResult Result(List<ChannelItemInfo> items) =>
            new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    [Route("/EmbyImmichChannelProbe/Image", "GET,HEAD")]
    [Authenticated(AllowLocalOnly = true)]
    public sealed class GetProbeImage { }

    [Route("/EmbyImmichChannelProbe/Refresh", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class RefreshProbe { }

    [Route("/EmbyImmichChannelProbe/ScanSyntheticGallery", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class ScanSyntheticGallery { }

    public sealed class ProbeGalleryScanService : IService, IRequiresRequest
    {
        private const string LibraryName = "EmbyImmich synthetic gallery b049ab7e";
        private readonly ILibraryManager library;
        private readonly IFileSystem fileSystem;
        private readonly IServerConfigurationManager configuration;
        public IRequest Request { get; set; }

        public ProbeGalleryScanService(ILibraryManager library, IFileSystem fileSystem, IServerConfigurationManager configuration)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        }

        public async Task<object> Post(ScanSyntheticGallery request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            var configurations = configuration.ApplicationPaths?.PluginConfigurationsPath;
            if (string.IsNullOrWhiteSpace(configurations))
                throw new InvalidOperationException("The plugin configuration directory is unavailable.");
            var plugins = Directory.GetParent(Path.GetFullPath(configurations))?.FullName
                ?? throw new InvalidOperationException("The plugin directory is unavailable.");
            var root = Path.Combine(plugins, "EmbyImmichGalleryProbe-b049ab7e");
            var paths = new[] { Path.Combine(root, "Direct", "albums"), Path.Combine(root, "Export", "albums") };
            var folders = library.GetVirtualFolders();
            var folder = folders.SingleOrDefault(item => item.Name == LibraryName);
            if (folder?.Locations == null || folder.Locations.Length != paths.Length ||
                !paths.All(path => folder.Locations.Any(location => SamePath(path, location))))
                throw new InvalidOperationException("The exact synthetic gallery and its two paths must be registered.");
            foreach (var path in paths)
            {
                EnsureNoLinks(root);
                var physical = library.GetItemById(library.GetNewItemId(path, typeof(Folder))) as Folder;
                if (physical == null || !SamePath(path, physical.Path))
                    throw new InvalidOperationException("A synthetic gallery directory is not indexed.");
                await physical.ValidateChildren(new Progress<double>(), Request.CancellationToken,
                    new MetadataRefreshOptions(fileSystem), true).ConfigureAwait(false);
            }
            return new { Message = "Synthetic gallery scan completed." };
        }

        private static bool SamePath(string first, string second) =>
            !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
            string.Equals(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar),
                Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static void EnsureNoLinks(string path)
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException("The synthetic gallery directory is unavailable.");
            var pending = new Stack<string>();
            pending.Push(path);
            while (pending.Count != 0)
            {
                var current = pending.Pop();
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Synthetic gallery paths cannot contain links.");
                if (Directory.Exists(current))
                    foreach (var child in Directory.EnumerateFileSystemEntries(current)) pending.Push(child);
            }
        }
    }

    public sealed class ProbeImageService : IService, IRequiresRequest
    {
        private readonly IHttpResultFactory results;
        public ProbeImageService(IHttpResultFactory results) => this.results = results ?? throw new ArgumentNullException(nameof(results));
        public IRequest Request { get; set; }
        public object Get(GetProbeImage request)
        {
            if (Request == null) throw new InvalidOperationException("The request is unavailable.");
            return results.GetResult(Request, ProbeImage.Open(), "image/png", null);
        }
        public object Head(GetProbeImage request) => Get(request);
    }

    public sealed class ProbeRefreshService : IService, IRequiresRequest
    {
        private readonly IChannelManager channels;
        public ProbeRefreshService(IChannelManager channels) =>
            this.channels = channels ?? throw new ArgumentNullException(nameof(channels));
        public IRequest Request { get; set; }

        public async Task<object> Post(RefreshProbe request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            var channel = channels.GetChannel<ProbeChannel>() ??
                throw new InvalidOperationException("The synthetic probe channel is unavailable.");
            using (ProbeImportScope.Enter())
                await channels.RefreshChannelContent(channel, 2, null, Request.CancellationToken).ConfigureAwait(false);
            return new { Message = "Synthetic probe refresh completed." };
        }
    }

    internal sealed class ProbeImportScope : IDisposable
    {
        private static readonly AsyncLocal<bool> Current = new AsyncLocal<bool>();
        private readonly bool previous;
        private ProbeImportScope() { previous = Current.Value; Current.Value = true; }
        internal static bool IsActive => Current.Value;
        internal static ProbeImportScope Enter() => new ProbeImportScope();
        public void Dispose() => Current.Value = previous;
    }

    internal static class ProbeImage
    {
        internal static Stream Open() => typeof(ProbeImage).Assembly.GetManifestResourceStream("EmbyImmich.ChannelProbe.Sample.png")
            ?? throw new InvalidOperationException("The synthetic probe image is missing.");
    }
}
