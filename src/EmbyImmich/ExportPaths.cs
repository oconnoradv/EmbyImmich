using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace EmbyImmich
{
    internal static class ExportPaths
    {
        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".tif", ".tiff", ".avif", ".dng", ".cr2", ".cr3", ".nef", ".arw" };
        private static readonly HashSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".mp4", ".mov", ".mkv", ".avi", ".m4v", ".webm", ".mpeg", ".mpg", ".3gp", ".mts", ".m2ts" };

        internal static string ValidateRoot(string root, bool requireEmpty)
        {
            var full = GetFullRootPath(root);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException("The output directory must already exist.");
            EnsureNoLinks(full);
            if (requireEmpty && Directory.EnumerateFileSystemEntries(full).Any())
                throw new InvalidOperationException("The output directory must be empty.");
            return full;
        }

        internal static string GetFullRootPath(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
                throw new ArgumentException("Specify an absolute output directory.", nameof(root));
            var full = Path.GetFullPath(root);
            if (!string.Equals(Path.GetPathRoot(root), Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Specify a fully qualified output directory.", nameof(root));
            return full;
        }

        internal static void EnsureNoLinks(string path)
        {
            var current = new DirectoryInfo(Path.GetFullPath(path));
            while (current != null)
            {
                if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("The output path must not contain symbolic links or junctions.");
                current = current.Parent;
            }
        }

        internal static string GetExtension(ImmichAsset asset)
        {
            var index = asset.OriginalFileName.LastIndexOf('.');
            var extension = index < 0 ? "" : asset.OriginalFileName.Substring(index);
            var allowed = asset.Type == "IMAGE" ? ImageExtensions : VideoExtensions;
            if (!allowed.Contains(extension))
                throw new InvalidDataException("An asset has an unsupported filename extension.");
            return extension.ToLowerInvariant();
        }
        internal static string MediaType(string name)
        {
            var extension = Path.GetExtension(name);
            return ImageExtensions.Contains(extension) ? "IMAGE" : VideoExtensions.Contains(extension) ? "VIDEO" : null;
        }

        internal static string GetAlbumDirectory(ImmichAlbum album)
        {
            var name = new StringBuilder();
            for (var index = 0; index < album.Name.Length && name.Length < 48; index++)
            {
                var character = album.Name[index];
                if (char.IsHighSurrogate(character) && index + 1 < album.Name.Length &&
                    char.IsLowSurrogate(album.Name[index + 1]))
                {
                    if (name.Length + 2 > 48) break;
                    name.Append(character).Append(album.Name[++index]);
                    continue;
                }
                if (char.IsSurrogate(character) || char.IsControl(character) ||
                    char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format ||
                    "<>:\"/\\|?*".IndexOf(character) >= 0)
                    name.Append('_');
                else
                    name.Append(character);
            }
            var safeName = name.ToString().Trim().TrimEnd('.', ' ');
            if (string.IsNullOrEmpty(safeName)) safeName = "Album";
            return safeName + " - " + album.Id.ToString("D");
        }
    }
}
