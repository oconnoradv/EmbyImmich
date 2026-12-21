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
using MediaBrowser.Controller.Entities;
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
            FileAttributes attributes;
            try { attributes = File.GetAttributes(file); }
            catch (FileNotFoundException) { return new List<CreatedLibrary>(); }
            catch (DirectoryNotFoundException) { return new List<CreatedLibrary>(); }
            ExportPaths.EnsureNoLinks(directory);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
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
            var missing = new HashSet<CreatedLibrary>();
            if (dropContents)
            {
                // Preflight every recorded root before removing any library or local content.
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (ContentDirectoryMissing(entry.Path))
                    {
                        missing.Add(entry);
                        result.CleanedKinds.Add(entry.Kind);
                        continue;
                    }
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
                    if (missing.Contains(entry)) continue;
                    if (ContentDirectoryMissing(entry.Path))
                        throw new DirectoryNotFoundException("A library's content directory became unavailable during reset. Settings and ownership records were retained.");
                    if (entry.Kind == "Export")
                        deleted += await ManagedExport.DropResetContentsAsync(System.IO.Path.GetDirectoryName(entry.Path), token).ConfigureAwait(false);
                    if (entry.Kind == "Direct") deleted += DirectCatalog.DropResetContents(entry.Path);
                }
            }
            var indexed = RemoveIndexedContent(library, entries, token);
            result.Message = "Reset removed " + removed + " recorded plugin-created Emby libraries. " +
                "Removed " + indexed.Removed + " indexed content items. " +
                (dropContents ? "Deleted " + deleted + " managed local files. Unmanaged files were retained. " :
                    "Local contents were retained. ") +
                "Immich originals and unrelated or untracked Emby libraries were not changed." +
                (missing.Count == 0 ? "" : " " + MissingContentsMessage(missing.Count)) +
                (indexed.Shared == 0 ? "" : " Indexed content shared with unrelated Emby libraries was retained.");
            return result;
        }

        internal async Task<int> DeleteAlbumAsync(ILibraryManager library, Guid albumId, ImmichConfiguration settings,
            string directAlbumsPath, Func<string, CancellationToken, Task> scan, CancellationToken token)
        {
            if (albumId == Guid.Empty) throw new ArgumentException("Choose a saved album.");
            RecordVerifiedLegacyLibraries(library, settings, directAlbumsPath);
            var entries = Read();
            var missing = new HashSet<CreatedLibrary>();
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                Find(library, entry);
                if (ContentDirectoryMissing(entry.Path)) { missing.Add(entry); continue; }
                if (entry.Kind == "Export")
                    await ManagedExport.CheckAlbumDeletionAsync(System.IO.Path.GetDirectoryName(entry.Path), albumId, token).ConfigureAwait(false);
                else DirectCatalog.CheckResetContents(entry.Path, albumId);
            }
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (missing.Contains(entry)) continue;
                if (ContentDirectoryMissing(entry.Path))
                    throw new DirectoryNotFoundException("A library's content directory became unavailable during album deletion. Retry after checking its storage.");
                if (entry.Kind == "Export")
                    await ManagedExport.DeleteAlbumAsync(System.IO.Path.GetDirectoryName(entry.Path), albumId, token).ConfigureAwait(false);
                else DirectCatalog.DropResetContents(entry.Path, albumId);
                if (Find(library, entry) != null) await scan(entry.Path, token).ConfigureAwait(false);
            }
            RemoveIndexedContent(library, entries.Where(missing.Contains).ToList(), token, albumId);
            return missing.Count;
        }

        private static (int Removed, int Shared) RemoveIndexedContent(ILibraryManager library,
            List<CreatedLibrary> entries, CancellationToken token, Guid? onlyAlbum = null)
        {
            var removed = 0;
            var shared = 0;
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (library.GetVirtualFolders().Any(folder => !entries.Any(record => record.ItemId == folder.ItemId) &&
                    folder.Locations != null && folder.Locations.Any(path => ContainsPath(path, entry.Path) ||
                        ContainsPath(entry.Path, path))))
                {
                    shared++;
                    continue;
                }
                Func<BaseItem, bool> selected = item => item.Path != null && ContainsPath(entry.Path, item.Path) &&
                    (!onlyAlbum.HasValue || IsAlbumPath(entry.Path, item.Path, onlyAlbum.Value));
                var query = new InternalItemsQuery { PathStartsWith = entry.Path, Recursive = true,
                    GroupByPresentationUniqueKey = false };
                var items = library.GetItemList(query).Where(selected).OrderByDescending(item => item.Path.Length).ToList();
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (library.GetItemById(item.InternalId) == null) continue;
                    if (item is Folder && library.GetItemList(new InternalItemsQuery { Parent = item, Recursive = true })
                        .Any(child => child.Path == null || !selected(child)))
                        throw new InvalidOperationException("A recorded library folder contains indexed items outside the cleanup scope. Its index was retained to protect unrelated content.");
                    library.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false });
                    removed++;
                }
                if (library.GetItemList(query).Any(selected))
                    throw new InvalidOperationException("Emby did not remove all recorded library index items. Local files were not deleted by index cleanup; check the library database and retry.");
            }
            return (removed, shared);
        }

        private static bool IsAlbumPath(string root, string path, Guid album)
        {
            if (SamePath(root, path)) return false;
            var relative = System.IO.Path.GetFullPath(path).Substring(System.IO.Path.GetFullPath(root)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar).Length).TrimStart(System.IO.Path.DirectorySeparatorChar);
            var name = relative.Split(System.IO.Path.DirectorySeparatorChar)[0];
            return name.Equals(album.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(" - " + album.ToString("D"), StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsPath(string root, string path)
        {
            var fullRoot = System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            var fullPath = System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            var comparison = System.IO.Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return fullRoot.Equals(fullPath, comparison) || fullPath.StartsWith(fullRoot + System.IO.Path.DirectorySeparatorChar, comparison);
        }

        internal static string MissingContentsMessage(int count) =>
            count + " recorded content directories were not found and were not touched. " +
            "They may have been deleted or their storage may be unavailable; ownership records were retained. " +
            "If storage returns, previously retained content may still exist.";

        private static bool ContentDirectoryMissing(string path)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            if ((attributes & FileAttributes.Directory) == 0)
                throw new InvalidDataException("A recorded content directory has been replaced by a file.");
            ExportPaths.EnsureNoLinks(path);
            using (var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator()) entries.MoveNext();
            return false;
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

        private VirtualFolderInfo Find(ILibraryManager library, CreatedLibrary entry)
        {
            var folder = library.GetVirtualFolders().SingleOrDefault(item => item.ItemId == entry.ItemId);
            if (folder == null) return null;
            var entries = Read().Where(record => record.ItemId == entry.ItemId).ToArray();
            var direct = entries.SingleOrDefault(record => record.Kind == "Direct");
            var gallery = direct != null && string.Equals(folder.Name, ImmichGallery.Name, StringComparison.OrdinalIgnoreCase);
            var allowed = entries.Select(record => record.Path).ToList();
            if (gallery) allowed.Add(ImmichGallery.PlaceholderPath(direct.Path));
            if (folder.Locations == null || !folder.Locations.Any(path => SamePath(path, entry.Path)) ||
                folder.Locations.Any(path => !allowed.Any(known => SamePath(path, known))) ||
                (!gallery && folder.Locations.Length != 1))
                throw new InvalidOperationException("A recorded plugin library's location has changed. Restore its location or remove it manually before resetting.");
            return folder;
        }

        private static bool SamePath(string first, string second) =>
            string.Equals(System.IO.Path.GetFullPath(first).TrimEnd(System.IO.Path.DirectorySeparatorChar),
                System.IO.Path.GetFullPath(second).TrimEnd(System.IO.Path.DirectorySeparatorChar),
                System.IO.Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
