using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Services;

namespace EmbyImmich
{
    public sealed class LibraryCreationResult
    {
        public string Name { get; set; }
        public bool Created { get; set; }
        public string ItemId { get; set; }
    }

    public sealed class ExportLibraryService : IService, IRequiresRequest
    {
        private readonly ILibraryManager library;
        private readonly CreatedLibraries createdLibraries;
        private readonly string pluginConfigurationsPath;
        public IRequest Request { get; set; }
        public ExportLibraryService(ILibraryManager library, IServerConfigurationManager configuration)
            : this(library, new CreatedLibraries(configuration.ApplicationPaths), configuration.ApplicationPaths.PluginConfigurationsPath) { }
        internal ExportLibraryService(ILibraryManager library, CreatedLibraries createdLibraries = null, string pluginConfigurationsPath = null)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.createdLibraries = createdLibraries;
            this.pluginConfigurationsPath = pluginConfigurationsPath;
        }

        public object Post(CreateImmichLibrary request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!ImmichService.ExportGate.Wait(0)) throw new InvalidOperationException("Wait for the active refresh or settings operation before creating the library.");
            try
            {
                var settings = Plugin.Instance.ReadSettings();
                return CreateGalleryForRoot(settings.OutputRoot);
            }
            finally { ImmichService.ExportGate.Release(); }
        }

        private LibraryCreationResult CreateGalleryForRoot(string outputRoot)
        {
            var root = ExportPaths.ValidateRoot(outputRoot, false);
            var albums = Path.Combine(root, "albums");
            if (!Directory.Exists(albums)) throw new InvalidOperationException("Export at least one album before creating the gallery.");
            ExportPaths.EnsureNoLinks(albums);
            var direct = Path.Combine(Path.GetFullPath(pluginConfigurationsPath), "EmbyImmich", "DirectCatalog", "albums");
            var gallery = new ImmichGallery(library, createdLibraries, direct, root).Ensure();
            ImmichGallery.LabelRoots(library, gallery, direct, pluginConfigurationsPath);
            LibraryArtwork.ApplyIfMissing(library, ImmichGallery.ResolveRoot(library, gallery), pluginConfigurationsPath, "Gallery");
            return new LibraryCreationResult { Name = gallery.Name, ItemId = gallery.ItemId };
        }

        internal LibraryCreationResult CreateForRoot(string outputRoot, bool queueScan = true, string configuredName = null)
        {
            var root = ExportPaths.ValidateRoot(outputRoot, false);
            var paths = new[] { Path.Combine(root, "albums") }
                .Where(Directory.Exists).ToArray();
            if (paths.Length == 0) throw new InvalidOperationException("Export at least one album before creating the library.");
            foreach (var path in paths) ExportPaths.EnsureNoLinks(path);
            var name = ImmichLibraryNames.Validate(configuredName ?? ImmichLibraryNames.DefaultExport, "Export library name");
            var folders = library.GetVirtualFolders();
            var matching = folders.Where(folder => folder.Locations != null &&
                folder.Locations.Any(location => paths.Any(path => Covers(location, path) || Covers(path, location)))).ToArray();
            if (matching.Length != 0)
            {
                if (matching.Length == 1 && IsMixed(matching[0].CollectionType) &&
                    paths.All(path => matching[0].Locations.Any(location => Covers(location, path))))
                {
                    if (matching[0].LibraryOptions != null && (!matching[0].LibraryOptions.EnablePhotos ||
                        matching[0].LibraryOptions.CollapseSingleItemFolders))
                        throw new InvalidOperationException("Enable photos and disable collapsing single-item folders in the existing export library.");
                    ApplyArtwork(matching[0], paths.Single());
                    return new LibraryCreationResult { Name = matching[0].Name, Created = false, ItemId = matching[0].ItemId };
                }
                throw new InvalidOperationException("These export folders already belong to a library. Configure it as Mixed Content and include all existing export roots.");
            }
            if (folders.Any(folder => string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("An unrelated library already uses the requested Export library name (" + name + "); choose another name or configure that library manually.");
            var options = new LibraryOptions
            {
                ContentType = "",
                EnablePhotos = true,
                CollapseSingleItemFolders = false,
                EnableRealtimeMonitor = false,
                SaveLocalMetadata = false,
                PathInfos = paths.Select(path => new MediaPathInfo { Path = path }).ToArray()
            };
            library.AddVirtualFolder(name, "", options, queueScan);
            var created = library.GetVirtualFolders().Single(folder => folder.Name == name);
            createdLibraries?.Record("Export", created, paths.Single());
            ApplyArtwork(created, paths.Single());
            return new LibraryCreationResult
            {
                Name = name, Created = true,
                ItemId = created.ItemId
            };
        }

        private void ApplyArtwork(MediaBrowser.Model.Entities.VirtualFolderInfo folder, string albumsPath)
        {
            if (pluginConfigurationsPath == null || createdLibraries == null ||
                folder.Locations?.Length != 1 || !Covers(folder.Locations[0], albumsPath) ||
                !Covers(albumsPath, folder.Locations[0]) || !createdLibraries.Owns("Export", folder, albumsPath)) return;
            long internalId;
            Guid id;
            var root = long.TryParse(folder.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out internalId) ?
                library.GetItemById(internalId) : Guid.TryParse(folder.ItemId, out id) ? library.GetItemById(id) : null;
            LibraryArtwork.ApplyIfMissing(library, root, pluginConfigurationsPath, "Export");
        }

        internal bool IsReadyForRoot(string outputRoot)
        {
            if (string.IsNullOrWhiteSpace(outputRoot) || !Path.IsPathRooted(outputRoot)) return false;
            var albums = Path.Combine(Path.GetFullPath(outputRoot), "albums");
            return Directory.Exists(albums) && library.GetVirtualFolders().Any(folder =>
                IsMixed(folder.CollectionType) && folder.LibraryOptions?.EnablePhotos == true &&
                !folder.LibraryOptions.CollapseSingleItemFolders && folder.Locations != null &&
                folder.Locations.Any(location => Covers(location, albums)));
        }

        internal async Task CreateAndScanAsync(string outputRoot, IFileSystem fileSystem, User owner,
            Action<ExportProgress> progress, CancellationToken token, bool normalize = true)
        {
            progress(new ExportProgress { Stage = "Creating or checking export library" });
            var result = CreateGalleryForRoot(outputRoot);
            long internalId;
            Guid id;
            var root = long.TryParse(result.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out internalId) ?
                library.GetItemById(internalId) : Guid.TryParse(result.ItemId, out id) ? library.GetItemById(id) : null;
            if (root == null) throw new InvalidOperationException("The export library has no indexed root yet. Check Emby's library configuration and retry.");
            progress(new ExportProgress { Stage = "Scanning export library" });
            var albums = Path.Combine(Path.GetFullPath(outputRoot), "albums");
            var physical = await AlbumIndex.ScanAsync(library, fileSystem, albums, token).ConfigureAwait(false);
            ImmichGallery.Label(library, physical, "Export");
            progress(new ExportProgress { Stage = "Verifying export album and media index" });
            var folders = library.GetItemList(new InternalItemsQuery
            {
                User = owner, Parent = physical, GroupByPresentationUniqueKey = true, Recursive = false
            });
            var playback = ManagedExport.PlaybackSources(outputRoot, normalize);
            foreach (var directory in Directory.GetDirectories(albums))
            {
                token.ThrowIfCancellationRequested();
                ExportPaths.EnsureNoLinks(directory);
                var folder = folders.OfType<Folder>().SingleOrDefault(item => Covers(item.Path, directory) && Covers(directory, item.Path))
                    ?? throw new InvalidOperationException("An exported album is missing from the user's folder index.");
                var media = library.GetItemList(new InternalItemsQuery
                {
                    User = owner, Parent = folder, GroupByPresentationUniqueKey = true, Recursive = false
                });
                foreach (var file in Directory.GetFiles(directory).Where(file => ExportPaths.MediaType(file) != null))
                {
                    var expected = ExportPaths.MediaType(file);
                    var source = playback.TryGetValue(file, out var copy) ? copy : file;
                    if (!media.Any(item => item.Path == source && (expected == "IMAGE" ? item is Photo : item is Video)))
                        throw new InvalidOperationException("An exported photo or video is missing or misclassified in the user's album index.");
                }
            }
            if (!IsReadyForRoot(outputRoot)) throw new InvalidOperationException("The export library is not configured for visible mixed photo/video album folders.");
        }

        internal static bool IsMixed(string type) => string.IsNullOrEmpty(type);
        internal static bool Covers(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
            var parent = Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar);
            var child = Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar);
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(parent, child, comparison) || child.StartsWith(parent + Path.DirectorySeparatorChar, comparison);
        }
    }
}
