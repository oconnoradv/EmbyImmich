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

namespace EmbyImmich
{
    public sealed class ExportItemResolver : IItemResolver
    {
        private readonly Func<string> outputRoot;
        private readonly IFileSystem fileSystem;
        private readonly ILibraryManager library;
        private readonly IServerConfigurationManager configuration;
        private readonly Func<bool> normalize;
        public ExportItemResolver(IFileSystem fileSystem, ILibraryManager library, IServerConfigurationManager configuration)
            : this(() => Plugin.Instance.ReadSettings().OutputRoot, fileSystem, library, configuration,
                () => Plugin.Instance.ReadSettings().NormalizeExportVideos) { }
        internal ExportItemResolver(Func<string> outputRoot, IFileSystem fileSystem,
            ILibraryManager library, IServerConfigurationManager configuration, Func<bool> normalize = null)
        {
            this.outputRoot = outputRoot ?? throw new ArgumentNullException(nameof(outputRoot));
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            this.normalize = normalize ?? (() => true);
        }
        public ResolverPriority Priority => ResolverPriority.First;

        public MultiItemResolverResult ResolveMultiple(Folder parent, List<FileSystemMetadata> files,
            List<FileSystemMetadata> originalFiles, LibraryOptions options, BaseItem[] collectionFolders, IDirectoryService directoryService)
        {
            var configured = outputRoot();
            if (parent == null || string.IsNullOrWhiteSpace(parent.Path) || string.IsNullOrWhiteSpace(configured) ||
                !Path.IsPathRooted(configured) || options == null || !ExportLibraryService.IsMixed(options.ContentType))
                return null;
            var albums = Path.Combine(Path.GetFullPath(configured), "albums");
            var path = Path.GetFullPath(parent.Path).TrimEnd(Path.DirectorySeparatorChar);
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var albumRoot = string.Equals(path, albums, comparison);
            var albumFolder = string.Equals(Path.GetDirectoryName(path), albums, comparison);
            if (!albumRoot && !albumFolder) return null;
            ExportPaths.EnsureNoLinks(path);
            var result = new MultiItemResolverResult { Items = new List<BaseItem>(), ExtraFiles = new List<FileSystemMetadata>() };
            var playback = albumFolder ? ManagedExport.PlaybackSources(configured, normalize()) : new Dictionary<string, string>();
            foreach (var file in files)
            {
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(file.FullName)), path, comparison))
                    throw new InvalidDataException("An export scan returned a file outside its album directory.");
                if (file.IsDirectory && albumRoot)
                {
                    ExportPaths.EnsureNoLinks(file.FullName);
                    result.Items.Add(Initialize(new Folder { Path = file.FullName, Name = AlbumName(file.Name) }, file, parent));
                }
                else if (!file.IsDirectory && albumFolder)
                {
                    if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Export scan paths must not contain symbolic links.");
                    var type = ExportPaths.MediaType(file.Name);
                    if (type == "IMAGE") result.Items.Add(Initialize(new Photo { Path = file.FullName, Name = Path.GetFileNameWithoutExtension(file.Name) }, file, parent));
                    else if (type == "VIDEO")
                    {
                        var video = Initialize(new Video { Path = file.FullName, Name = Path.GetFileNameWithoutExtension(file.Name) }, file, parent);
                        if (playback.TryGetValue(file.FullName, out var copy)) video.Path = copy;
                        result.Items.Add(video);
                    }
                    else result.ExtraFiles.Add(file);
                }
                else result.ExtraFiles.Add(file);
            }
            return result;
        }
        private BaseItem Initialize(BaseItem item, FileSystemMetadata file, Folder parent)
        {
            ResolverHelper.SetInitialItemValues(item, file, parent, fileSystem, library, configuration);
            return item;
        }
        private static string AlbumName(string name)
        {
            Guid id;
            return name.Length > 39 && name.Substring(name.Length - 39, 3) == " - " &&
                Guid.TryParseExact(name.Substring(name.Length - 36), "D", out id) ? name.Substring(0, name.Length - 39) : name;
        }
    }
}
