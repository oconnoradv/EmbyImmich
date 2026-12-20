using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Controller;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;

namespace EmbyImmich
{
    internal sealed class DirectCatalog
    {
        internal const string LibraryName = ImmichLibraryNames.DefaultDirect;
        internal const string AlbumMetadataName = ".immich-direct-album.json";
        internal const string AssetMetadataExtension = ".immich-direct.json";

        private readonly ILibraryManager library;
        private readonly IUserManager users;
        private readonly IFileSystem fileSystem;
        private readonly IServerConfigurationManager configuration;
        private readonly IServerApplicationHost serverHost;
        private readonly DirectMediaVerification verification;

        internal DirectCatalog(ILibraryManager library, IUserManager users, IFileSystem fileSystem,
            IServerConfigurationManager configuration, IServerApplicationHost serverHost, DirectMediaVerification verification)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            this.serverHost = serverHost ?? throw new ArgumentNullException(nameof(serverHost));
            this.verification = verification ?? throw new ArgumentNullException(nameof(verification));
        }

        internal static string GetRoot(IApplicationPaths paths)
        {
            if (paths == null) throw new ArgumentNullException(nameof(paths));
            if (string.IsNullOrWhiteSpace(paths.PluginConfigurationsPath))
                throw new InvalidOperationException("The Emby plugin configuration directory is unavailable.");
            return Path.Combine(Path.GetFullPath(paths.PluginConfigurationsPath), "EmbyImmich", "DirectCatalog");
        }

        internal static VirtualFolderInfo FindLibrary(ILibraryManager library, string albumsRoot,
            string configuredName = null, CreatedLibraries ownership = null) =>
            library.GetVirtualFolders().SingleOrDefault(folder =>
                folder.Locations?.Length == 1 && SamePath(folder.Locations[0], albumsRoot) &&
                (string.Equals(folder.Name, configuredName ?? LibraryName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(folder.Name, LibraryName, StringComparison.OrdinalIgnoreCase) ||
                    ownership?.Owns("Direct", folder, albumsRoot) == true) &&
                ExportLibraryService.IsMixed(folder.CollectionType) && folder.LibraryOptions?.EnablePhotos == true &&
                !folder.LibraryOptions.CollapseSingleItemFolders);

        internal async Task RefreshAsync(ImmichConfiguration settings, long owner, Action<ExportProgress> progress,
            CancellationToken token, RefreshCheckpoints checkpoints = null)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            RequireAdministrator(users, owner);
            if (!settings.EnableNativeDirect || string.IsNullOrWhiteSpace(settings.DirectAlbumIds))
                throw new InvalidOperationException("Enable Direct and select at least one album before refreshing.");

            var selected = ImmichService.ParseAlbumIds(settings.DirectAlbumIds);
            var root = GetRoot(configuration.ApplicationPaths);
            var albumsPath = Path.Combine(root, "albums");
            EnsureNotLink(root);
            EnsureNotLink(albumsPath);
            var baseUrl = await DirectMediaReferences.GetLoopbackBaseUrlAsync(settings, serverHost, token).ConfigureAwait(false);
            var catalog = new List<DirectAlbumMetadata>();
            var checkpoint = checkpoints?.Begin(settings, "Direct", owner);
            var fingerprints = new Dictionary<Guid, string>();
            var reusable = new HashSet<Guid>();
            using (var client = CreateClient(settings))
            {
                var albums = await client.GetAlbumsAsync(token).ConfigureAwait(false);
                foreach (var id in selected)
                {
                    token.ThrowIfCancellationRequested();
                    var album = albums.SingleOrDefault(item => item.Id == id)
                        ?? throw new InvalidOperationException("A selected Direct album is unavailable to the Immich account.");
                    progress?.Invoke(new ExportProgress { Stage = "Refreshing Direct album", Album = album.Name });
                    var assets = await client.GetAlbumAssetsAsync(album, token).ConfigureAwait(false);
                    var fingerprint = RefreshCheckpoints.Inventory(album, assets);
                    fingerprints.Add(id, fingerprint);
                    if (checkpoint != null && checkpoint.Albums.TryGetValue(id, out var saved) &&
                        saved.Fingerprint == fingerprint && RefreshCheckpoints.HasVersions(assets)) reusable.Add(id);
                    var metadata = new DirectAlbumMetadata
                    {
                        Id = album.Id,
                        Name = album.Name,
                        Owner = owner,
                        Assets = new List<DirectAssetMetadata>()
                    };
                    foreach (var asset in assets)
                    {
                        token.ThrowIfCancellationRequested();
                        var contentType = DirectMediaService.ContentType(asset);
                        var reference = DirectMediaReferences.Issue(settings, owner, album.Id, asset.Id);
                        metadata.Assets.Add(new DirectAssetMetadata
                        {
                            AlbumId = album.Id,
                            Id = asset.Id,
                            Name = asset.OriginalFileName,
                            Type = asset.Type,
                            ContentType = contentType,
                            Owner = owner,
                            MediaUrl = DirectMediaReferences.GetMediaUrl(baseUrl, album.Id, asset.Id,
                                Path.GetExtension(asset.OriginalFileName), reference)
                        });
                    }
                    if (reusable.Contains(id))
                    {
                        var previousPath = Path.Combine(albumsPath, id.ToString("D"), AlbumMetadataName);
                        EnsureNotLink(previousPath);
                        if (!File.Exists(previousPath)) reusable.Remove(id);
                        else
                        {
                            if (new FileInfo(previousPath).Length > 32 * 1024 * 1024)
                                throw new InvalidDataException("Retained Direct metadata is too large.");
                            var previous = JsonSerializer.Deserialize<DirectAlbumMetadata>(File.ReadAllText(previousPath));
                            if (previous?.Id != id || previous.Owner != owner || previous.Assets == null)
                                throw new InvalidDataException("Retained Direct metadata no longer matches its album and owner.");
                            foreach (var asset in metadata.Assets)
                            {
                                var retained = previous.Assets.SingleOrDefault(value => value.Id == asset.Id && value.Type == asset.Type);
                                if (retained == null) { reusable.Remove(id); break; }
                                asset.Container = retained.Container; asset.RunTimeTicks = retained.RunTimeTicks;
                                asset.MediaStreams = retained.MediaStreams;
                            }
                        }
                    }
                    catalog.Add(metadata);
                }
            }

            EnsureCatalogDirectories(root, albumsPath);
            WriteCatalog(albumsPath, catalog, token);
            EnsureLibrary(albumsPath, settings.DirectLibraryName);
            RequireRestrictedLibrary(users, library, settings.DirectLibraryName, albumsPath);
            var direct = library.GetVirtualFolders().Single(folder =>
                folder.Locations?.Length == 1 && SamePath(folder.Locations[0], albumsPath) &&
                (string.Equals(folder.Name, settings.DirectLibraryName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(folder.Name, LibraryName, StringComparison.OrdinalIgnoreCase) ||
                    new CreatedLibraries(configuration.ApplicationPaths).Owns("Direct", folder, albumsPath)));
            long internalId;
            Guid rootId;
            var indexedRoot = long.TryParse(direct.ItemId, out internalId) ? library.GetItemById(internalId) :
                Guid.TryParse(direct.ItemId, out rootId) ? library.GetItemById(rootId) : null;
            if (indexedRoot == null)
                throw new InvalidOperationException("The Direct library has no indexed root; check the library configuration and retry.");
            progress?.Invoke(new ExportProgress { Stage = "Scanning Direct catalog" });
            await AlbumIndex.ScanAsync(library, fileSystem, albumsPath, token).ConfigureAwait(false);
            progress?.Invoke(new ExportProgress { Stage = "Verifying Direct catalog index", Total = catalog.Sum(album => album.Assets.Count) });
            VerifyIndex(library, users.GetUserById(owner), albumsPath, catalog, token);
            var summaries = new List<string>();
            var completed = 0;
            var processed = 0;
            using (var client = CreateClient(settings))
            {
                foreach (var album in catalog)
                {
                    token.ThrowIfCancellationRequested();
                    string verified;
                    if (reusable.Contains(album.Id) && await verification.CanRetainAsync(albumsPath, album, token).ConfigureAwait(false))
                        verified = checkpoint.Albums[album.Id].Verification;
                    else
                    {
                        verified = await verification.VerifyAsync(albumsPath, new[] { album }, users.GetUserById(owner), value =>
                        {
                            value.Total = catalog.Sum(item => item.Assets.Count);
                            if (value.Counts != null) value.Counts.Unchanged += processed;
                            value.CompletedAlbums = completed;
                            progress?.Invoke(value);
                        }, token).ConfigureAwait(false);
                        var inventory = new ImmichAlbum(album.Id, album.Name, album.Assets.Count, null);
                        var current = await client.GetAlbumAssetsAsync(inventory, token).ConfigureAwait(false);
                        if (fingerprints[album.Id] != RefreshCheckpoints.Inventory(inventory, current))
                            throw new InvalidOperationException("A Direct album changed during refresh; resume to recheck it.");
                        WriteCatalog(albumsPath, catalog, token);
                        checkpoints?.CompleteAlbum("Direct", checkpoint, album.Id, fingerprints[album.Id], verified);
                    }
                    // Retained checkpoints still need missing artwork filled on ordinary refresh.
                    var thumbnails = await verification.FillVideoThumbnailsAsync(albumsPath, album, client, token).ConfigureAwait(false);
                    var thumbnailInventory = new ImmichAlbum(album.Id, album.Name, album.Assets.Count, null);
                    var thumbnailAssets = await client.GetAlbumAssetsAsync(thumbnailInventory, token).ConfigureAwait(false);
                    if (fingerprints[album.Id] != RefreshCheckpoints.Inventory(thumbnailInventory, thumbnailAssets))
                        throw new InvalidOperationException("A Direct album changed during thumbnail refresh; resume to recheck it.");
                    summaries.Add(album.Name + ": " + verified + "\n" + thumbnails);
                    completed++;
                    processed += album.Assets.Count;
                    progress?.Invoke(new ExportProgress { Stage = "Direct album verified", Album = album.Name,
                        Total = catalog.Sum(item => item.Assets.Count), Counts = new ManagedResult { Unchanged = processed },
                        CompletedAlbums = completed });
                }
            }
            WriteCatalog(albumsPath, catalog, token);
            RequireAdministrator(users, owner);
            RequireRestrictedLibrary(users, library, settings.DirectLibraryName, albumsPath);
            progress?.Invoke(new ExportProgress
            {
                Stage = "Direct catalog refreshed",
                Total = catalog.Sum(album => album.Assets.Count),
                Counts = new ManagedResult { Unchanged = catalog.Sum(album => album.Assets.Count) },
                MediaVerification = string.Join("\n", summaries), CompletedAlbums = completed
            });
        }

        internal static void VerifyIndex(ILibraryManager library, User owner, string albumsPath,
            IReadOnlyCollection<DirectAlbumMetadata> albums, CancellationToken token)
        {
            if (owner == null) throw new UnauthorizedAccessException("An identified Direct owner is required.");
            var physical = library.GetItemById(library.GetNewItemId(albumsPath, typeof(Folder))) as Folder
                ?? throw new InvalidOperationException("The Direct albums directory was not indexed.");
            var folders = library.GetItemList(new InternalItemsQuery
            {
                User = owner, Parent = physical, Recursive = false, GroupByPresentationUniqueKey = true
            });
            foreach (var album in albums)
            {
                token.ThrowIfCancellationRequested();
                var directory = Path.Combine(albumsPath, album.Id.ToString("D"));
                var albumItemId = library.GetNewItemId(directory, typeof(Folder));
                var folder = folders.SingleOrDefault(item => item.Id == albumItemId) as Folder;
                if (folder == null || folder.ParentId != physical.InternalId || !SamePath(folder.Path, directory))
                    throw new InvalidOperationException("A Direct album is missing from ordinary grouped user browsing.");
                var media = library.GetItemList(new InternalItemsQuery
                {
                    User = owner, Parent = folder, Recursive = false, GroupByPresentationUniqueKey = true
                });
                foreach (var asset in album.Assets)
                {
                    token.ThrowIfCancellationRequested();
                    var anchor = Path.Combine(directory, asset.Id.ToString("D") + AssetMetadataExtension);
                    var type = asset.Type == "IMAGE" ? typeof(Photo) : typeof(Video);
                    var itemId = library.GetNewItemId(anchor, type);
                    var item = media.SingleOrDefault(candidate => candidate.Id == itemId);
                    if (item == null)
                        throw new InvalidOperationException("A Direct " + type.Name + " is missing from ordinary grouped user browsing. Album: " +
                            album.Name + "; file: " + asset.Name + ". Check Emby's log for the underlying album scan error.");
                    if (item.GetType() != type || item.ParentId != folder.InternalId || item.Path != asset.MediaUrl)
                        throw new InvalidOperationException("A Direct " + type.Name + " has an incorrect type, parent, or media source. Album: " +
                            album.Name + "; file: " + asset.Name + ".");
                }
            }
        }

        internal void EnsureLibrary(string albumsPath, string configuredName = null)
        {
            var name = ImmichLibraryNames.Validate(configuredName ?? LibraryName, "Direct library name");
            var folders = library.GetVirtualFolders();
            var owners = new CreatedLibraries(configuration.ApplicationPaths);
            var atPath = folders.Where(folder => folder.Locations?.Length == 1 && SamePath(folder.Locations[0], albumsPath)).ToArray();
            if (atPath.Length > 1)
                throw new InvalidOperationException("More than one Emby library uses the Direct catalog path. Resolve the duplicate library locations before refreshing.");
            var existing = atPath.SingleOrDefault();
            if (existing != null)
            {
                var owned = owners.Owns("Direct", existing, albumsPath);
                var legacy = string.Equals(existing.Name, LibraryName, StringComparison.OrdinalIgnoreCase);
                if (!legacy && !owned && !string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The Direct catalog path already belongs to an untracked library. Move it or create the Direct library manually; its ownership will not be assumed.");
                if (!ExportLibraryService.IsMixed(existing.CollectionType) ||
                    existing.LibraryOptions == null || !existing.LibraryOptions.EnablePhotos ||
                    existing.LibraryOptions.CollapseSingleItemFolders)
                    throw new InvalidOperationException("Configure the Direct library as Mixed Content with photos enabled, single-item folders visible, and only the Direct catalog location.");
                var nameCollision = folders.Any(folder => folder.ItemId != existing.ItemId &&
                    string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase));
                if (nameCollision && !string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The requested Direct library name is already in use by another Emby library. Choose a different name.");
                if (owned)
                    LibraryArtwork.ApplyIfMissing(library, GetRootItem(existing), configuration.ApplicationPaths.PluginConfigurationsPath, "Direct");
                return;
            }
            if (folders.Any(folder => string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("An unrelated library already uses the requested Direct library name; choose another name or configure that library manually.");
            if (folders.Any(folder => folder.Locations != null &&
                folder.Locations.Any(path => SameOrContains(path, albumsPath) || SameOrContains(albumsPath, path))))
                throw new InvalidOperationException("The Direct catalog path already belongs to another Emby library.");

            var added = library.AddVirtualFolder(name, "", new LibraryOptions
            {
                ContentType = "",
                EnablePhotos = true,
                CollapseSingleItemFolders = false,
                EnableRealtimeMonitor = false,
                SaveLocalMetadata = false,
                PathInfos = new[] { new MediaPathInfo { Path = albumsPath } }
            }, false);
            var created = library.GetVirtualFolders().Single(folder =>
                string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase));
            owners.Record("Direct", created, albumsPath);
            LibraryArtwork.ApplyIfMissing(library, added ?? GetRootItem(created),
                configuration.ApplicationPaths.PluginConfigurationsPath, "Direct");
        }

        private BaseItem GetRootItem(VirtualFolderInfo folder)
        {
            long internalId;
            if (long.TryParse(folder.ItemId, out internalId)) return library.GetItemById(internalId);
            Guid id;
            return Guid.TryParse(folder.ItemId, out id) ? library.GetItemById(id) : null;
        }

        internal static void CheckResetContents(string albumsPath, Guid? onlyAlbum = null)
        {
            if (!Directory.Exists(albumsPath)) return;
            ExportPaths.EnsureNoLinks(albumsPath);
            foreach (var directory in Directory.GetDirectories(albumsPath))
            {
                ExportPaths.EnsureNoLinks(directory);
                Guid albumId;
                if (!Guid.TryParseExact(Path.GetFileName(directory), "D", out albumId)) continue;
                if (onlyAlbum.HasValue && onlyAlbum.Value != albumId) continue;
                if (onlyAlbum.HasValue && Directory.EnumerateFileSystemEntries(directory).Any(path =>
                    Directory.Exists(path) || Path.GetFileName(path) != AlbumMetadataName && !IsAssetMetadataName(Path.GetFileName(path))))
                    throw new InvalidOperationException("The Direct album contains unmanaged content. Move it before deleting the album.");
                foreach (var file in Directory.GetFiles(directory))
                {
                    var name = Path.GetFileName(file);
                    if (name != AlbumMetadataName && !IsAssetMetadataName(name)) continue;
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 ||
                        new FileInfo(file).Length > 32 * 1024 * 1024)
                        throw new InvalidDataException("Direct reset refuses linked or oversized metadata.");
                    if (name == AlbumMetadataName)
                    {
                        if (JsonSerializer.Deserialize<DirectAlbumMetadata>(File.ReadAllText(file))?.Id != albumId)
                            throw new InvalidDataException("Direct reset refuses mismatched album metadata.");
                    }
                    else
                    {
                        var asset = JsonSerializer.Deserialize<DirectAssetMetadata>(File.ReadAllText(file));
                        if (asset == null || asset.AlbumId != albumId ||
                            name != asset.Id.ToString("D") + AssetMetadataExtension)
                            throw new InvalidDataException("Direct reset refuses mismatched asset metadata.");
                    }
                }
            }
        }

        internal static int DropResetContents(string albumsPath, Guid? onlyAlbum = null)
        {
            CheckResetContents(albumsPath, onlyAlbum);
            if (!Directory.Exists(albumsPath)) return 0;
            var deleted = 0;
            foreach (var directory in Directory.GetDirectories(albumsPath))
            {
                Guid id;
                if (!Guid.TryParseExact(Path.GetFileName(directory), "D", out id)) continue;
                if (onlyAlbum.HasValue && onlyAlbum.Value != id) continue;
                ExportPaths.EnsureNoLinks(directory);
                foreach (var file in Directory.GetFiles(directory))
                {
                    var name = Path.GetFileName(file);
                    if (name != AlbumMetadataName && !IsAssetMetadataName(name)) continue;
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Direct metadata changed during reset; remaining files were retained.");
                    File.Delete(file);
                    deleted++;
                }
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            return deleted;
        }

        internal static void RequireRestrictedLibrary(IUserManager userManager, ILibraryManager libraryManager,
            string configuredName = null, string albumsPath = null)
        {
            var folders = libraryManager.GetVirtualFolders();
            var direct = folders?.SingleOrDefault(folder => !string.IsNullOrWhiteSpace(albumsPath) ?
                folder.Locations?.Length == 1 && SamePath(folder.Locations[0], albumsPath) :
                string.Equals(folder.Name, configuredName ?? LibraryName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(folder.Name, LibraryName, StringComparison.OrdinalIgnoreCase));
            if (direct == null)
                throw new InvalidOperationException("The Direct library is not registered.");
            var folderIds = new[] { direct.ItemId, direct.Id, direct.Guid }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .SelectMany(value =>
                {
                    Guid id;
                    return Guid.TryParse(value, out id) ? new[] { value, id.ToString("N"), id.ToString("D") } : new[] { value };
                }).ToArray();
            foreach (var user in userManager.GetUserList(new UserQuery()))
            {
                var policy = userManager.GetUserPolicy(user);
                if (policy == null) throw new UnauthorizedAccessException("An Emby user policy is unavailable.");
                if (policy.IsAdministrator || policy.IsDisabled) continue;
                var enabled = policy.EnabledFolders ?? Array.Empty<string>();
                if (policy.EnableAllFolders || (folderIds.Length == 0 && enabled.Length != 0) ||
                    enabled.Any(id => folderIds.Contains(id, StringComparer.OrdinalIgnoreCase)))
                    throw new UnauthorizedAccessException("Restrict the Direct library to administrators before refreshing Direct.");
            }
        }

        internal static void RequireAdministrator(IUserManager userManager, long userId)
        {
            var user = userId > 0 ? userManager.GetUserById(userId) : null;
            if (user == null)
                throw new UnauthorizedAccessException("An identified Emby administrator is required for Direct catalog refresh.");
            var policy = userManager.GetUserPolicy(user);
            if (policy == null || !policy.IsAdministrator || policy.IsDisabled || !policy.EnableMediaPlayback)
                throw new UnauthorizedAccessException("Direct is restricted to active administrators with media playback enabled.");
        }

        private static void EnsureCatalogDirectories(string root, string albumsPath)
        {
            EnsureNotLink(root);
            Directory.CreateDirectory(root);
            EnsureNotLink(root);
            Directory.CreateDirectory(albumsPath);
            EnsureNotLink(albumsPath);
        }

        private static void EnsureNotLink(string path)
        {
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The Direct catalog cannot use symbolic links or reparse points.");
        }

        private static void EnsureNoReparsePoints(string path)
        {
            EnsureNotLink(path);
            foreach (var file in Directory.GetFiles(path))
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The Direct catalog cannot use symbolic links or reparse points.");
            foreach (var directory in Directory.GetDirectories(path))
                EnsureNoReparsePoints(directory);
        }

        private static void WriteCatalog(string albumsPath, IReadOnlyCollection<DirectAlbumMetadata> albums,
            CancellationToken token)
        {
            var selectedIds = new HashSet<string>(albums.Select(album => album.Id.ToString("D")), StringComparer.OrdinalIgnoreCase);
            foreach (var directory in Directory.GetDirectories(albumsPath))
            {
                token.ThrowIfCancellationRequested();
                EnsureNoReparsePoints(directory);
                var id = Path.GetFileName(directory);
                Guid albumId;
                if (Guid.TryParseExact(id, "D", out albumId) && !selectedIds.Contains(id))
                {
                    foreach (var file in Directory.GetFiles(directory))
                    {
                        var name = Path.GetFileName(file);
                        if (name == AlbumMetadataName || IsAssetMetadataName(name))
                            File.Delete(file);
                    }
                    if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                }
            }

            foreach (var album in albums)
            {
                token.ThrowIfCancellationRequested();
                var directory = Path.Combine(albumsPath, album.Id.ToString("D"));
                EnsureNotLink(directory);
                Directory.CreateDirectory(directory);
                WriteJson(Path.Combine(directory, AlbumMetadataName), album);

                var retained = new HashSet<string>(album.Assets.Select(asset =>
                    asset.Id.ToString("D") + AssetMetadataExtension), StringComparer.OrdinalIgnoreCase);
                foreach (var existing in Directory.GetFiles(directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (string.Equals(Path.GetFileName(existing), AlbumMetadataName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsAssetMetadataName(Path.GetFileName(existing)) &&
                        !retained.Contains(Path.GetFileName(existing)))
                        File.Delete(existing);
                }
                foreach (var asset in album.Assets)
                {
                    token.ThrowIfCancellationRequested();
                    WriteJson(Path.Combine(directory, asset.Id.ToString("D") + AssetMetadataExtension), asset);
                }
            }
        }

        private static bool IsAssetMetadataName(string name)
        {
            Guid id;
            return name.EndsWith(AssetMetadataExtension, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name.Substring(0, name.Length - AssetMetadataExtension.Length), "D", out id);
        }

        private static void WriteJson<T>(string path, T value)
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The Direct catalog cannot write through a symbolic link.");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(value));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private static ImmichClient CreateClient(ImmichConfiguration settings)
        {
            Uri server;
            if (!Uri.TryCreate(settings.ServerUrl, UriKind.Absolute, out server))
                throw new ArgumentException("Specify an absolute Immich server URL.");
            return new ImmichClient(server, settings.ApiKey, settings.AllowInsecureHttp);
        }

        private static bool SamePath(string first, string second)
        {
            try
            {
                return string.Equals(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar),
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static bool SameOrContains(string parent, string child)
        {
            try
            {
                var canonicalParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar);
                var canonicalChild = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar);
                var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(canonicalParent, canonicalChild, comparison) ||
                    canonicalChild.StartsWith(canonicalParent + Path.DirectorySeparatorChar, comparison);
            }
            catch { return false; }
        }
    }

    public sealed class DirectCatalogItemResolver : IItemResolver
    {
        private readonly string albumsRoot;
        private readonly IFileSystem fileSystem;
        private readonly ILibraryManager library;
        private readonly IServerConfigurationManager configuration;

        public DirectCatalogItemResolver(IFileSystem fileSystem, ILibraryManager library,
            IServerConfigurationManager configuration)
            : this(DirectCatalog.GetRoot(configuration.ApplicationPaths), fileSystem, library, configuration) { }

        internal DirectCatalogItemResolver(string root, IFileSystem fileSystem, ILibraryManager library,
            IServerConfigurationManager configuration)
        {
            albumsRoot = Path.GetFullPath(Path.Combine(root, "albums")).TrimEnd(Path.DirectorySeparatorChar);
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        }

        public ResolverPriority Priority => ResolverPriority.First;

        public MultiItemResolverResult ResolveMultiple(Folder parent, List<FileSystemMetadata> files,
            List<FileSystemMetadata> originalFiles, LibraryOptions options, BaseItem[] collectionFolders,
            IDirectoryService directoryService)
        {
            if (parent == null || string.IsNullOrWhiteSpace(parent.Path) || options == null ||
                !ExportLibraryService.IsMixed(options.ContentType)) return null;
            var parentPath = Canonical(parent.Path);
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(parentPath, albumsRoot, comparison))
            {
                if ((File.GetAttributes(parent.Path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The Direct catalog cannot read through a symbolic link.");
                return ResolveAlbums(parent, files);
            }
            if (!string.Equals(Path.GetDirectoryName(parentPath), albumsRoot, comparison))
                return null;
            EnsureCatalogPath(parentPath);

            DirectAlbumMetadata album;
            var albumPath = Path.Combine(parentPath, DirectCatalog.AlbumMetadataName);
            if (!File.Exists(albumPath)) return null;
            album = Read<DirectAlbumMetadata>(albumPath);
            if (!string.Equals(Path.GetFileName(parentPath), album.Id.ToString("D"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A Direct album catalog path does not match its stored ID.");
            return ResolveAssets(parent, files, album);
        }

        private MultiItemResolverResult ResolveAlbums(Folder parent, List<FileSystemMetadata> files)
        {
            var result = NewResult();
            foreach (var file in files)
            {
                if (!file.IsDirectory)
                {
                    result.ExtraFiles.Add(file);
                    continue;
                }
                if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The Direct catalog cannot read through a symbolic link.");
                if (!string.Equals(Path.GetDirectoryName(Canonical(file.FullName)), albumsRoot,
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException("A Direct album path is outside the configured metadata root.");
                var metadataPath = Path.Combine(file.FullName, DirectCatalog.AlbumMetadataName);
                if (!File.Exists(metadataPath))
                {
                    result.ExtraFiles.Add(file);
                    continue;
                }
                var metadata = Read<DirectAlbumMetadata>(metadataPath);
                if (!string.Equals(Path.GetFileName(file.FullName), metadata.Id.ToString("D"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A Direct album catalog path does not match its stored ID.");
                var item = new Folder { Name = metadata.Name, Path = file.FullName };
                ResolverHelper.SetInitialItemValues(item, file, parent, fileSystem, library, configuration);
                result.Items.Add(item);
            }
            return result;
        }

        private MultiItemResolverResult ResolveAssets(Folder parent, List<FileSystemMetadata> files,
            DirectAlbumMetadata album)
        {
            var result = NewResult();
            foreach (var file in files)
            {
                if (!string.Equals(Path.GetDirectoryName(Canonical(file.FullName)), Canonical(parent.Path),
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException("A Direct asset scan returned a path outside its album directory.");
                if (string.Equals(file.Name, DirectCatalog.AlbumMetadataName, StringComparison.OrdinalIgnoreCase))
                {
                    result.ExtraFiles.Add(file);
                    continue;
                }
                if (file.IsDirectory || !file.Name.EndsWith(DirectCatalog.AssetMetadataExtension, StringComparison.OrdinalIgnoreCase))
                {
                    result.ExtraFiles.Add(file);
                    continue;
                }
                var asset = Read<DirectAssetMetadata>(file.FullName);
                if (asset.AlbumId != album.Id ||
                    !string.Equals(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file.Name)),
                        asset.Id.ToString("D"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A Direct asset catalog path does not match its stored ID.");
                if (string.IsNullOrWhiteSpace(asset.Name) ||
                    !DirectMediaReferences.IsMediaUrlFor(asset.MediaUrl, album.Id, asset.Id,
                        Path.GetExtension(asset.Name)))
                    throw new InvalidDataException("Direct media metadata contains an invalid handoff URL.");

                BaseItem item;
                if (asset.Type == "IMAGE")
                {
                    var photo = new Photo
                    {
                        Name = Path.GetFileNameWithoutExtension(asset.Name),
                        Path = file.FullName
                    };
                    item = photo;
                }
                else if (asset.Type == "VIDEO")
                {
                    item = new Video
                    {
                        Name = Path.GetFileNameWithoutExtension(asset.Name),
                        Path = file.FullName,
                        Container = asset.Container ?? Path.GetExtension(asset.Name).TrimStart('.').ToLowerInvariant(),
                        RunTimeTicks = asset.RunTimeTicks,
                        MediaStreams = asset.MediaStreams ?? new List<MediaStream>()
                    };
                }
                else
                {
                    throw new InvalidDataException("A Direct asset has an unsupported media type.");
                }

                ResolverHelper.SetInitialItemValues(item, file, parent, fileSystem, library, configuration);
                // Anchor-derived IDs stay stable while content uses the handoff and the image provider supplies previews.
                item.Path = asset.MediaUrl;
                result.Items.Add(item);
            }
            return result;
        }

        private static MultiItemResolverResult NewResult() =>
            new MultiItemResolverResult { Items = new List<BaseItem>(), ExtraFiles = new List<FileSystemMetadata>() };

        private static T Read<T>(string path)
            where T : class
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Direct catalog metadata cannot be a symbolic link.");
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Direct catalog metadata is empty.");
        }

        private static string Canonical(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

        private void EnsureCatalogPath(string path)
        {
            if (!string.Equals(Path.GetDirectoryName(path), albumsRoot,
                Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("A Direct catalog path is outside the configured metadata root.");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The Direct catalog cannot read through a symbolic link.");
        }
    }

    internal sealed class DirectAlbumMetadata
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public long Owner { get; set; }
        public List<DirectAssetMetadata> Assets { get; set; } = new List<DirectAssetMetadata>();
    }

    internal sealed class DirectAssetMetadata
    {
        public Guid AlbumId { get; set; }
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Type { get; set; }
        public string Container { get; set; }
        public long? RunTimeTicks { get; set; }
        public List<MediaStream> MediaStreams { get; set; }
        public string ContentType { get; set; }
        public long Owner { get; set; }
        public string MediaUrl { get; set; }
    }
}
