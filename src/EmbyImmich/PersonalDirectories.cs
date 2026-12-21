using System;
using System.IO;
using System.Linq;
using System.Text;

namespace EmbyImmich
{
    internal static class PersonalDirectories
    {
        private const string MarkerName = ".embyimmich-personal-owner";

        internal static string ValidateBase(string value, string sharedExport)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var path = ExportPaths.ValidateRoot(value, false);
            if (SamePath(path, Path.GetPathRoot(path)))
                throw new ArgumentException("Choose a dedicated personal base directory, not a filesystem root.");
            ValidateSeparation(path, sharedExport);
            return path;
        }

        internal static void ValidateSeparation(string personalBase, string sharedExport)
        {
            if (string.IsNullOrWhiteSpace(personalBase) || string.IsNullOrWhiteSpace(sharedExport)) return;
            var path = Path.GetFullPath(personalBase);
            var shared = Path.GetFullPath(sharedExport);
            if (Contains(path, shared) || Contains(shared, path))
                throw new ArgumentException("The personal base and shared Export directories must not overlap.");
        }

        internal static PersonalDirectory Prepare(Guid user, string userName, string baseDirectory,
            string sharedExport, PersonalDirectory previous)
        {
            if (user == Guid.Empty) throw new ArgumentException("An identified Emby user is required.");
            var root = ValidateBase(baseDirectory, sharedExport);
            if (root == null) throw new ArgumentException("A personal base directory is required.");
            if (previous != null && SamePath(root, previous.BaseDirectory))
            {
                ValidateIdentity(user, previous);
                var previousPath = Path.Combine(root, previous.Name);
                try
                {
                    File.GetAttributes(previousPath);
                    ValidateStored(user, root, previous);
                    return previous;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }

            var name = previous == null ? DirectoryName(user, userName) : previous.Name;
            if (!ValidName(name, user)) throw new InvalidDataException("The saved personal directory name is invalid.");
            var target = Path.Combine(root, name);
            if (Directory.Exists(target) || File.Exists(target))
                throw new IOException("The personal directory already exists but is not registered. Existing files were not changed.");
            var token = Guid.NewGuid().ToString("N");
            var staging = Path.Combine(root, ".embyimmich-preparing-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(staging) || File.Exists(staging))
                throw new IOException("The personal directory staging path already exists.");
            var marker = Path.Combine(staging, MarkerName);
            var created = false;
            try
            {
                Directory.CreateDirectory(staging);
                created = true;
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(token);
                ExportPaths.EnsureNoLinks(root);
                Directory.Move(staging, target);
                created = false;
                return new PersonalDirectory { BaseDirectory = root, Name = name, Marker = token };
            }
            finally
            {
                if (created)
                {
                    if (File.Exists(marker) && File.ReadAllText(marker, Encoding.UTF8) == token) File.Delete(marker);
                    if (Directory.Exists(staging) && !Directory.EnumerateFileSystemEntries(staging).Any()) Directory.Delete(staging);
                }
            }
        }

        internal static string DirectoryName(Guid user, string name)
        {
            if (user == Guid.Empty) throw new ArgumentException("An identified Emby user is required.");
            var safe = new StringBuilder();
            foreach (var character in name ?? string.Empty)
            {
                if (safe.Length >= 40) break;
                safe.Append((character >= 'a' && character <= 'z') || (character >= 'A' && character <= 'Z') ||
                    (character >= '0' && character <= '9') || character == '-' || character == '_' ? character : '_');
            }
            var prefix = safe.ToString().Trim('_', '-');
            if (prefix.Length == 0) prefix = "user";
            return prefix + "-" + user.ToString("N");
        }

        private static void ValidateStored(Guid user, string root, PersonalDirectory previous)
        {
            ValidateIdentity(user, previous);
            var directory = Path.Combine(root, previous.Name);
            ExportPaths.EnsureNoLinks(directory);
            var marker = Path.Combine(directory, MarkerName);
            if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 ||
                File.ReadAllText(marker, Encoding.UTF8) != previous.Marker)
                throw new IOException("The personal directory ownership marker is missing or changed; existing files were not changed.");
        }

        private static void ValidateIdentity(Guid user, PersonalDirectory previous)
        {
            Guid token;
            if (!ValidName(previous.Name, user) || !Guid.TryParseExact(previous.Marker, "N", out token))
                throw new InvalidDataException("The saved personal directory identity is invalid.");
        }

        internal static bool ResetPrepared(Guid user, PersonalDirectory registered)
        {
            ValidateIdentity(user, registered);
            var directory = Path.Combine(registered.BaseDirectory, registered.Name);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory); }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            if ((attributes & FileAttributes.Directory) == 0)
                throw new InvalidDataException("A prepared personal directory has been replaced by a file.");
            ExportPaths.EnsureNoLinks(directory);
            var marker = Path.Combine(directory, MarkerName);
            try { attributes = File.GetAttributes(marker); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                File.ReadAllText(marker, Encoding.UTF8) != registered.Marker) return false;
            if (Directory.EnumerateFileSystemEntries(directory).Any(path => path != marker)) return false;
            File.Delete(marker);
            try { Directory.Delete(directory, false); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(registered.Marker);
                throw new IOException("A prepared personal directory changed during reset. Its ownership marker was restored; existing content was retained.", error);
            }
            return true;
        }

        private static bool ValidName(string name, Guid user) =>
            !string.IsNullOrWhiteSpace(name) && name == Path.GetFileName(name) &&
            name.EndsWith("-" + user.ToString("N"), StringComparison.Ordinal) &&
            name.All(character => (character >= 'a' && character <= 'z') || (character >= 'A' && character <= 'Z') ||
                (character >= '0' && character <= '9') || character == '-' || character == '_');

        private static bool SamePath(string first, string second) =>
            string.Equals(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

        private static bool Contains(string parent, string child)
        {
            var prefix = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var path = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(prefix, path, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(prefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }
}
