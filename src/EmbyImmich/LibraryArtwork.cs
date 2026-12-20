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
            if (kind != "Direct" && kind != "Export") throw new ArgumentException("Choose Direct or Export artwork.", nameof(kind));
            if (!(item is Folder)) throw new InvalidOperationException("The library root folder is unavailable.");

            var directory = Path.Combine(Path.GetFullPath(pluginConfigurationsPath), "EmbyImmich");
            var existing = item.GetImageInfo(ImageType.Primary, 0);
            if (existing != null && !(kind == "Direct" && IsLegacyDefault(existing.Path, directory))) return;
            Directory.CreateDirectory(directory);
            ExportPaths.EnsureNoLinks(directory);
            var fileName = kind + "LibraryDelivery.png";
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

        private static bool IsLegacyDefault(string path, string directory)
        {
            if (!string.Equals(path, Path.Combine(directory, "DirectLibrary.png"),
                Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !File.Exists(path)) return false;
            ExportPaths.EnsureNoLinks(directory);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            using (var bundled = typeof(LibraryArtwork).Assembly.GetManifestResourceStream("EmbyImmich.Resources.DirectLibrary.png"))
            {
                if (bundled == null || new FileInfo(path).Length != bundled.Length) return false;
                using (var current = File.OpenRead(path))
                using (var hash = SHA256.Create())
                    return hash.ComputeHash(current).SequenceEqual(hash.ComputeHash(bundled));
            }
        }
    }
}
