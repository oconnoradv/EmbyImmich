using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;

namespace EmbyImmich
{
    internal static class AlbumIndex
    {
        internal static async Task<Folder> ScanAsync(ILibraryManager library, IFileSystem fileSystem,
            string albumsPath, CancellationToken token,
            Func<Folder, MetadataRefreshOptions, CancellationToken, Task> validate = null)
        {
            var path = Path.GetFullPath(albumsPath);
            var physical = library.GetItemById(library.GetNewItemId(path, typeof(Folder))) as Folder
                ?? throw new InvalidOperationException("The physical album directory is not registered in Emby's index.");
            if (!ExportLibraryService.Covers(physical.Path, path) || !ExportLibraryService.Covers(path, physical.Path))
                throw new InvalidOperationException("Emby's indexed album directory does not match the configured physical location.");
            token.ThrowIfCancellationRequested();
            var options = new MetadataRefreshOptions(fileSystem);
            if (validate == null)
                await physical.ValidateChildren(new Progress<double>(), token, options, true).ConfigureAwait(false);
            else
                await validate(physical, options, token).ConfigureAwait(false);
            return physical;
        }
    }
}
