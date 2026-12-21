using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.IO;

namespace EmbyImmich.ChannelProbe
{
    public sealed class ProbeGalleryItemResolver : IItemResolver
    {
        private readonly IFileSystem fileSystem;
        private readonly ILibraryManager library;
        private readonly IServerConfigurationManager configuration;
        private readonly string root;

        public ProbeGalleryItemResolver(IFileSystem fileSystem, ILibraryManager library, IServerConfigurationManager configuration)
        {
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            var configurations = configuration.ApplicationPaths?.PluginConfigurationsPath;
            if (string.IsNullOrWhiteSpace(configurations))
                throw new InvalidOperationException("The plugin configuration directory is unavailable.");
            var plugins = Directory.GetParent(Path.GetFullPath(configurations))?.FullName
                ?? throw new InvalidOperationException("The plugin directory is unavailable.");
            root = Path.Combine(plugins, "EmbyImmichGalleryProbe-b049ab7e");
        }

        public ResolverPriority Priority => ResolverPriority.First;

        public MultiItemResolverResult ResolveMultiple(Folder parent, List<FileSystemMetadata> files,
            List<FileSystemMetadata> originalFiles, LibraryOptions options, BaseItem[] collectionFolders,
            IDirectoryService directoryService)
        {
            if (parent == null || string.IsNullOrWhiteSpace(parent.Path) ||
                options == null || !string.IsNullOrEmpty(options.ContentType)) return null;
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!parent.Path.StartsWith(root + Path.DirectorySeparatorChar, comparison)) return null;
            var direct = Path.Combine(root, "Direct", "albums");
            var export = Path.Combine(root, "Export", "albums");
            var path = Path.GetFullPath(parent.Path).TrimEnd(Path.DirectorySeparatorChar);
            var directRoot = string.Equals(path, direct, comparison);
            var exportRoot = string.Equals(path, export, comparison);
            var directAlbum = string.Equals(path, Path.Combine(direct, "Synthetic Direct Album"), comparison);
            var exportAlbum = string.Equals(path, Path.Combine(export, "Synthetic Export Album"), comparison);
            if (!directRoot && !exportRoot && !directAlbum && !exportAlbum) return null;
            var gallery = library.GetVirtualFolders().SingleOrDefault(item =>
                item.Name == "EmbyImmich synthetic gallery b049ab7e");
            if (gallery?.Locations == null || gallery.Locations.Length != 2 ||
                !new[] { direct, export }.All(expected => gallery.Locations.Any(location =>
                    string.Equals(Path.GetFullPath(location).TrimEnd(Path.DirectorySeparatorChar), expected, comparison)))) return null;
            var result = new MultiItemResolverResult { Items = new List<BaseItem>(), ExtraFiles = new List<FileSystemMetadata>() };
            foreach (var file in files)
            {
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(file.FullName)), path, comparison) ||
                    (File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Synthetic gallery entries must be direct, non-link children.");
                BaseItem item = null;
                if (file.IsDirectory && ((directRoot && file.Name == "Synthetic Direct Album") ||
                    (exportRoot && file.Name == "Synthetic Export Album")))
                    item = new Folder { Path = file.FullName, Name = file.Name };
                else if (!file.IsDirectory && ((directAlbum && file.Name == "direct-test.jpg") ||
                    (exportAlbum && file.Name == "export-test.jpg")))
                    item = new Photo { Path = file.FullName, Name = Path.GetFileNameWithoutExtension(file.Name) };
                else if (!file.IsDirectory && ((directAlbum && file.Name == "direct-test.mp4") ||
                    (exportAlbum && file.Name == "export-test.mp4")))
                    item = new Video { Path = file.FullName, Name = Path.GetFileNameWithoutExtension(file.Name) };
                if (item == null) result.ExtraFiles.Add(file);
                else
                {
                    ResolverHelper.SetInitialItemValues(item, file, parent, fileSystem, library, configuration);
                    result.Items.Add(item);
                }
            }
            return result;
        }
    }
}
