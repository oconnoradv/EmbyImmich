using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace EmbyImmich
{
    internal sealed class CreatedLibrary
    {
        public string Kind { get; set; }
        public string ItemId { get; set; }
        public string Path { get; set; }
    }

    internal sealed class LibraryResetResult
    {
        internal string Message { get; set; }
        internal HashSet<string> CleanedKinds { get; } = new HashSet<string>(StringComparer.Ordinal);
        internal HashSet<Guid> CleanedAlbums { get; } = new HashSet<Guid>();
    }

    internal sealed class CreatedLibraries
    {
        private readonly string file;
        internal CreatedLibraries(IApplicationPaths paths)
            : this(System.IO.Path.Combine(paths.PluginConfigurationsPath, "EmbyImmich.libraries.json")) { }
        internal CreatedLibraries(string file) => this.file = file;

        internal void Record(string kind, VirtualFolderInfo folder, string path)
        {
            if (folder == null || string.IsNullOrWhiteSpace(folder.ItemId))
                throw new InvalidOperationException("The created library has no persistent Emby identity.");
            var entries = Read();
            entries.RemoveAll(entry => entry.Kind == kind && SamePath(entry.Path, path));
            entries.Add(new CreatedLibrary { Kind = kind, ItemId = folder.ItemId, Path = System.IO.Path.GetFullPath(path) });
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file));
                File.WriteAllText(temporary, JsonSerializer.Serialize(entries));
                if (File.Exists(file)) File.Replace(temporary, file, null);
                else File.Move(temporary, file);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal List<CreatedLibrary> Read()
        {
            var directory = System.IO.Path.GetDirectoryName(file);
            if (Directory.Exists(directory)) ExportPaths.EnsureNoLinks(directory);
            if (!File.Exists(file)) return new List<CreatedLibrary>();
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(file).Length > 1024 * 1024)
                throw new InvalidDataException("Plugin library ownership records must be a regular, bounded file.");
            var entries = JsonSerializer.Deserialize<List<CreatedLibrary>>(File.ReadAllText(file))
                ?? throw new InvalidDataException("Plugin library ownership records are invalid.");
            if (entries.Any(entry => entry == null || (entry.Kind != "Export" && entry.Kind != "Direct") ||
                string.IsNullOrWhiteSpace(entry.ItemId) || string.IsNullOrWhiteSpace(entry.Path) ||
                !System.IO.Path.IsPathRooted(entry.Path) || System.IO.Path.GetFileName(entry.Path) != "albums"))
                throw new InvalidDataException("Plugin library ownership records are invalid.");
            return entries;
        }

        internal bool Owns(string kind, VirtualFolderInfo folder, string path) =>
            folder != null && !string.IsNullOrWhiteSpace(folder.ItemId) &&
            Read().Any(entry => entry.Kind == kind && entry.ItemId == folder.ItemId && SamePath(entry.Path, path));

        internal async Task<LibraryResetResult> ResetAsync(ILibraryManager library, bool dropContents, CancellationToken token,
            ImmichConfiguration settings = null, string directAlbumsPath = null)
        {
            var result = new LibraryResetResult();
            if (settings != null) RecordVerifiedLegacyLibraries(library, settings, directAlbumsPath);
            var entries = Read();
            foreach (var entry in entries) Find(library, entry);
            if (dropContents)
            {
                // Preflight every recorded root before removing any library or local content.
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Directory.Exists(entry.Path))
                        throw new DirectoryNotFoundException("A recorded library's content directory is unavailable. Restore or mount it, or reset without dropping contents.");
                    if (entry.Kind == "Export")
                    {
                        await ManagedExport.CheckResetContentsAsync(System.IO.Path.GetDirectoryName(entry.Path), token).ConfigureAwait(false);
                        result.CleanedAlbums.UnionWith(ManagedExport.ResetAlbumIds(System.IO.Path.GetDirectoryName(entry.Path)));
                    }
                    if (entry.Kind == "Direct")
                    {
                        DirectCatalog.CheckResetContents(entry.Path);
                        foreach (var directory in Directory.GetDirectories(entry.Path))
                            if (Guid.TryParseExact(System.IO.Path.GetFileName(directory), "D", out var id) &&
                                File.Exists(System.IO.Path.Combine(directory, DirectCatalog.AlbumMetadataName)))
                                result.CleanedAlbums.Add(id);
                    }
                    result.CleanedKinds.Add(entry.Kind);
                }
            }
            var removed = 0;
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var folder = Find(library, entry);
                if (folder == null) continue;
                long id;
                if (!long.TryParse(folder.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out id))
                {
                    Guid guid;
                    if (!Guid.TryParse(folder.ItemId, out guid))
                        throw new InvalidOperationException("The created library's Emby identity cannot be resolved.");
                    id = library.GetItemById(guid)?.InternalId
                        ?? throw new InvalidOperationException("The created library's Emby identity cannot be resolved.");
                }
                library.RemoveVirtualFolder(id, false);
                if (library.GetVirtualFolders().Any(item => item.ItemId == folder.ItemId))
                    throw new InvalidOperationException("Emby did not remove the recorded library. Settings and remaining contents were retained; retry after checking Emby's library configuration.");
                removed++;
            }
            var deleted = 0;
            if (dropContents)
            {
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Directory.Exists(entry.Path))
                        throw new DirectoryNotFoundException("A library's content directory became unavailable during reset. Settings and ownership records were retained.");
                    if (entry.Kind == "Export")
                        deleted += await ManagedExport.DropResetContentsAsync(System.IO.Path.GetDirectoryName(entry.Path), token).ConfigureAwait(false);
                    if (entry.Kind == "Direct") deleted += DirectCatalog.DropResetContents(entry.Path);
                }
            }
            result.Message = "Reset removed " + removed + " recorded plugin-created Emby libraries. " +
                (dropContents ? "Deleted " + deleted + " managed local files. Unmanaged files were retained. " :
                    "Local contents were retained. ") +
                "Immich originals and unrelated or untracked Emby libraries were not changed.";
            return result;
        }

        internal async Task DeleteAlbumAsync(ILibraryManager library, Guid albumId, ImmichConfiguration settings,
            string directAlbumsPath, Func<string, CancellationToken, Task> scan, CancellationToken token)
        {
            if (albumId == Guid.Empty) throw new ArgumentException("Choose a saved album.");
            RecordVerifiedLegacyLibraries(library, settings, directAlbumsPath);
            var entries = Read();
            foreach (var entry in entries)
            {
                Find(library, entry);
                if (!Directory.Exists(entry.Path))
                    throw new DirectoryNotFoundException("A recorded library directory is unavailable. Restore or mount it before deleting an album.");
                if (entry.Kind == "Export")
                    await ManagedExport.CheckAlbumDeletionAsync(System.IO.Path.GetDirectoryName(entry.Path), albumId, token).ConfigureAwait(false);
                else DirectCatalog.CheckResetContents(entry.Path, albumId);
            }
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Kind == "Export")
                    await ManagedExport.DeleteAlbumAsync(System.IO.Path.GetDirectoryName(entry.Path), albumId, token).ConfigureAwait(false);
                else DirectCatalog.DropResetContents(entry.Path, albumId);
                if (Find(library, entry) != null) await scan(entry.Path, token).ConfigureAwait(false);
            }
        }

        private void RecordVerifiedLegacyLibraries(ILibraryManager library, ImmichConfiguration settings, string directAlbumsPath)
        {
            var entries = Read();
            var exportPath = string.IsNullOrWhiteSpace(settings.OutputRoot) || !System.IO.Path.IsPathRooted(settings.OutputRoot) ?
                null : System.IO.Path.Combine(System.IO.Path.GetFullPath(settings.OutputRoot), "albums");
            foreach (var folder in library.GetVirtualFolders())
            {
                if (entries.Any(entry => entry.ItemId == folder.ItemId) || !ExportLibraryService.IsMixed(folder.CollectionType) ||
                    folder.Locations == null || folder.Locations.Length != 1) continue;
                if (string.Equals(folder.Name, "Immich exports", StringComparison.OrdinalIgnoreCase) &&
                    exportPath != null && SamePath(folder.Locations[0], exportPath))
                {
                    ManagedExport.VerifyResetOwnership(settings.OutputRoot, settings.ServerUrl);
                    Record("Export", folder, exportPath);
                }
                else if (string.Equals(folder.Name, DirectCatalog.LibraryName, StringComparison.OrdinalIgnoreCase) &&
                    directAlbumsPath != null && SamePath(folder.Locations[0], directAlbumsPath))
                {
                    DirectCatalog.CheckResetContents(directAlbumsPath);
                    if (!Directory.Exists(directAlbumsPath) ||
                        !Directory.GetDirectories(directAlbumsPath).Any(directory =>
                            Guid.TryParseExact(System.IO.Path.GetFileName(directory), "D", out _) &&
                            File.Exists(System.IO.Path.Combine(directory, DirectCatalog.AlbumMetadataName))))
                        throw new InvalidDataException("The older Direct library has no verifiable plugin catalog. Remove that library manually.");
                    Record("Direct", folder, directAlbumsPath);
                }
            }
        }

        private static VirtualFolderInfo Find(ILibraryManager library, CreatedLibrary entry)
        {
            var folder = library.GetVirtualFolders().SingleOrDefault(item => item.ItemId == entry.ItemId);
            if (folder != null && (folder.Locations == null || folder.Locations.Length != 1 ||
                !SamePath(folder.Locations[0], entry.Path)))
                throw new InvalidOperationException("A recorded plugin library's location has changed. Restore its location or remove it manually before resetting.");
            return folder;
        }

        private static bool SamePath(string first, string second) =>
            string.Equals(System.IO.Path.GetFullPath(first).TrimEnd(System.IO.Path.DirectorySeparatorChar),
                System.IO.Path.GetFullPath(second).TrimEnd(System.IO.Path.DirectorySeparatorChar),
                System.IO.Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
