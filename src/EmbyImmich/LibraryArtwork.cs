using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace EmbyImmich
{
    internal static class LibraryArtwork
    {
        internal static void ApplyIfMissing(ILibraryManager library, BaseItem item, string pluginConfigurationsPath, string kind)
        {
            if (kind != "Direct" && kind != "Export" && kind != "Gallery") throw new ArgumentException("Choose gallery artwork.", nameof(kind));
            if (!(item is Folder)) throw new InvalidOperationException("The library root folder is unavailable.");

            var directory = Path.Combine(Path.GetFullPath(pluginConfigurationsPath), "EmbyImmich");
            var existing = item.GetImageInfo(ImageType.Primary, 0);
            if (existing != null && (kind == "Gallery" || !IsLegacyDefault(existing.Path, directory, kind))) return;
            Directory.CreateDirectory(directory);
            ExportPaths.EnsureNoLinks(directory);
            var fileName = kind == "Gallery" ? "ImmichLibrary.png" : kind + "LibraryDeliveryWide.png";
            var path = Path.Combine(directory, fileName);
            if (!File.Exists(path))
            {
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var resource = typeof(LibraryArtwork).Assembly.GetManifestResourceStream("EmbyImmich.Resources." + fileName))
                    {
                        if (resource == null) throw new InvalidOperationException("The bundled library artwork is missing.");
                        using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            resource.CopyTo(destination);
                    }
                    File.Move(temporary, path);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            else if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The library artwork path must be a regular file.");

            item.SetImage(new ItemImageInfo { Path = path, Type = ImageType.Primary }, 0);
            library.UpdateImages(item);
        }

        private static bool IsLegacyDefault(string path, string directory, string kind)
        {
            var names = kind == "Direct" ? new[] { "DirectLibrary.png", "DirectLibraryDelivery.png" } :
                new[] { "ExportLibraryDelivery.png" };
            var name = names.SingleOrDefault(value => string.Equals(path, Path.Combine(directory, value),
                Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (name == null || !File.Exists(path)) return false;
            ExportPaths.EnsureNoLinks(directory);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            using (var bundled = typeof(LibraryArtwork).Assembly.GetManifestResourceStream("EmbyImmich.Resources." + name))
            {
                if (bundled == null || new FileInfo(path).Length != bundled.Length) return false;
                using (var current = File.OpenRead(path))
                using (var hash = SHA256.Create())
                    return hash.ComputeHash(current).SequenceEqual(hash.ComputeHash(bundled));
            }
        }

        internal static string ResetDefaults(string pluginConfigurationsPath, ILibraryManager library)
        {
            var directory = Path.Combine(Path.GetFullPath(pluginConfigurationsPath), "EmbyImmich");
            try { File.GetAttributes(directory); }
            catch (FileNotFoundException) { return ""; }
            catch (DirectoryNotFoundException) { return ""; }
            ExportPaths.EnsureNoLinks(directory);
            var referenced = library.GetVirtualFolders().Select(folder =>
            {
                long id;
                Guid guid;
                return long.TryParse(folder.ItemId, out id) ? library.GetItemById(id) :
                    Guid.TryParse(folder.ItemId, out guid) ? library.GetItemById(guid) :
                    throw new InvalidOperationException("An Emby library identity cannot be resolved to check artwork ownership.");
            }).Where(item => item != null).Select(item => item.GetImageInfo(ImageType.Primary, 0)?.Path).ToArray();
            var retained = 0;
            foreach (var name in new[] { "DirectLibrary.png", "DirectLibraryDelivery.png", "ExportLibraryDelivery.png",
                "DirectLibraryDeliveryWide.png", "ExportLibraryDeliveryWide.png", "ImmichLibrary.png" })
            {
                var path = Path.Combine(directory, name);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new InvalidDataException("Bundled artwork cleanup refuses linked or directory-shaped files.");
                if (referenced.Any(value => string.Equals(value, path,
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                {
                    retained++;
                    continue;
                }
                using (var bundled = typeof(LibraryArtwork).Assembly.GetManifestResourceStream("EmbyImmich.Resources." + name))
                using (var current = File.OpenRead(path))
                using (var hash = SHA256.Create())
                {
                    if (bundled == null || current.Length != bundled.Length ||
                        !hash.ComputeHash(current).SequenceEqual(hash.ComputeHash(bundled)))
                    {
                        retained++;
                        continue;
                    }
                }
                File.Delete(path);
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, false);
            return retained == 0 ? "" : " Modified or still-referenced library artwork was retained.";
        }
    }
}
