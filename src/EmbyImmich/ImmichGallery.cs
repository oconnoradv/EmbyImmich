using System;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;

namespace EmbyImmich
{
    internal sealed class ImmichGallery
    {
        internal const string Name = "Immich Gallery";
        private readonly ILibraryManager library;
        private readonly CreatedLibraries ownership;
        private readonly string direct;
        private readonly string placeholder;
        private readonly string export;

        internal ImmichGallery(ILibraryManager library, CreatedLibraries ownership, string directAlbums, string outputRoot)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
            direct = Path.GetFullPath(directAlbums);
            placeholder = PlaceholderPath(direct);
            export = string.IsNullOrWhiteSpace(outputRoot) ? null :
                Path.Combine(ExportPaths.GetFullRootPath(outputRoot), "albums");
        }

        internal static string PlaceholderPath(string directAlbums) =>
            Path.Combine(Directory.GetParent(Path.GetDirectoryName(Path.GetFullPath(directAlbums))).FullName,
                "GalleryExport", "albums");

        internal VirtualFolderInfo Ensure()
        {
            var folders = library.GetVirtualFolders();
            var existing = folders.SingleOrDefault(folder =>
                folder.Locations != null && folder.Locations.Any(path => SamePath(path, direct)) &&
                string.Equals(folder.Name, Name, StringComparison.OrdinalIgnoreCase) &&
                ownership.Owns("Direct", folder, direct));
            var exportLocation = export != null && (Directory.Exists(export) ||
                (existing != null && existing.Locations.Any(path => SamePath(path, export)))) ? export : placeholder;
            if (Overlaps(direct, exportLocation) || (export != null && Overlaps(direct, export)))
                throw new InvalidOperationException("The Direct and Export gallery paths must be separate.");
            var candidatePaths = new[] { direct, exportLocation, export }.Where(path => path != null).ToArray();
            if (folders.Any(folder => folder != existing && folder.Locations != null &&
                folder.Locations.Any(location => candidatePaths.Any(path => Overlaps(location, path)))))
                throw new InvalidOperationException("A legacy or unrelated library uses an Immich Gallery location. Remove that library in Emby without deleting media, then retry.");
            if (existing == null && folders.Any(folder => string.Equals(folder.Name, Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("An untracked library already uses the Immich Gallery name.");

            EnsureDirectory(direct);
            if (SamePath(exportLocation, placeholder)) EnsureDirectory(placeholder);
            else if (Directory.Exists(exportLocation)) ExportPaths.EnsureNoLinks(exportLocation);

            if (existing == null)
            {
                library.AddVirtualFolder(Name, "", new LibraryOptions
                {
                    ContentType = "",
                    EnablePhotos = true,
                    CollapseSingleItemFolders = false,
                    EnableRealtimeMonitor = false,
                    SaveLocalMetadata = false,
                    PathInfos = new[] { new MediaPathInfo { Path = direct }, new MediaPathInfo { Path = exportLocation } }
                }, false);
                existing = library.GetVirtualFolders().Single(folder => string.Equals(folder.Name, Name, StringComparison.OrdinalIgnoreCase));
                CheckPaths(existing, direct, exportLocation);
                ownership.Record("Direct", existing, direct);
                if (!SamePath(exportLocation, placeholder)) ownership.Record("Export", existing, exportLocation);
                return existing;
            }

            if (!ExportLibraryService.IsMixed(existing.CollectionType) || existing.LibraryOptions == null ||
                !existing.LibraryOptions.EnablePhotos || existing.LibraryOptions.CollapseSingleItemFolders)
                throw new InvalidOperationException("Configure Immich Gallery as Mixed Content with photos enabled and single-item folders visible.");
            var locations = existing.Locations ?? Array.Empty<string>();
            if (!locations.Any(path => SamePath(path, direct)) ||
                locations.Any(path => !SamePath(path, direct) && !SamePath(path, placeholder) &&
                    (export == null || !SamePath(path, export))))
                throw new InvalidOperationException("Immich Gallery contains unexpected locations. Check its Emby library settings.");
            var item = ResolveRoot(library, existing);
            if (!locations.Any(path => SamePath(path, exportLocation)))
                library.AddMediaPaths(item, new[] { new MediaPathInfo { Path = exportLocation } }, false);
            if (!SamePath(exportLocation, placeholder) && locations.Any(path => SamePath(path, placeholder)))
                library.RemoveMediaPath(item.InternalId, placeholder);
            existing = library.GetVirtualFolders().Single(folder => folder.ItemId == existing.ItemId);
            CheckPaths(existing, direct, exportLocation);
            if (!SamePath(exportLocation, placeholder)) ownership.Record("Export", existing, exportLocation);
            return existing;
        }

        internal static CollectionFolder ResolveRoot(ILibraryManager library, VirtualFolderInfo folder)
        {
            BaseItem item = long.TryParse(folder.ItemId, out var id) ? library.GetItemById(id) :
                Guid.TryParse(folder.ItemId, out var guid) ? library.GetItemById(guid) : null;
            return item as CollectionFolder ?? throw new InvalidOperationException("The Immich Gallery root is unavailable.");
        }

        internal static void Label(ILibraryManager library, Folder folder, string name)
        {
            var fields = folder.LockedFields ?? Array.Empty<MetadataFields>();
            if (string.Equals(folder.Name, name, StringComparison.Ordinal) && fields.Contains(MetadataFields.Name)) return;
            folder.Name = name;
            folder.LockedFields = fields.Concat(new[] { MetadataFields.Name }).Distinct().ToArray();
            library.UpdateItem(folder, library.GetItemById(folder.ParentId), ItemUpdateType.MetadataEdit);
        }

        internal static void LabelRoots(ILibraryManager library, VirtualFolderInfo gallery, string direct,
            string pluginConfigurationsPath)
        {
            foreach (var path in gallery.Locations)
            {
                var folder = library.GetItemById(library.GetNewItemId(path, typeof(Folder))) as Folder
                    ?? throw new InvalidOperationException("An Immich Gallery location is not indexed.");
                if (!SamePath(folder.Path, path))
                    throw new InvalidOperationException("An indexed Immich Gallery location does not match its path.");
                var kind = SamePath(path, direct) ? "Direct" : "Export";
                Label(library, folder, kind);
                LibraryArtwork.ApplyIfMissing(library, folder, pluginConfigurationsPath, kind);
            }
        }

        internal static bool SamePath(string first, string second) =>
            !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
            ExportLibraryService.Covers(first, second) && ExportLibraryService.Covers(second, first);

        private static bool Overlaps(string first, string second) =>
            ExportLibraryService.Covers(first, second) || ExportLibraryService.Covers(second, first);

        private static void CheckPaths(VirtualFolderInfo folder, string direct, string export)
        {
            if (folder.Locations == null || folder.Locations.Length != 2 ||
                !folder.Locations.Any(path => SamePath(path, direct)) ||
                !folder.Locations.Any(path => SamePath(path, export)))
                throw new InvalidOperationException("Emby did not confirm both Immich Gallery locations.");
        }

        private static void EnsureDirectory(string path)
        {
            var parent = Path.GetDirectoryName(path);
            var missing = parent;
            while (!Directory.Exists(missing))
                missing = Path.GetDirectoryName(missing) ?? throw new InvalidOperationException("No existing gallery directory ancestor.");
            ExportPaths.EnsureNoLinks(missing);
            Directory.CreateDirectory(parent);
            ExportPaths.EnsureNoLinks(parent);
            Directory.CreateDirectory(path);
            ExportPaths.EnsureNoLinks(path);
        }
    }
}
