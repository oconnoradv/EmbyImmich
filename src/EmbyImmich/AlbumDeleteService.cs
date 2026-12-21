using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Services;

namespace EmbyImmich
{
    [Route("/EmbyImmich/Albums/Delete", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class DeleteImmichAlbum : IReturn<ImmichSettingsResponse>
    {
        public string AlbumId { get; set; }
        public bool Confirm { get; set; }
        public bool ConfirmContents { get; set; }
    }

    public sealed class AlbumDeleteService : IService, IRequiresRequest
    {
        private readonly ILibraryManager library;
        private readonly IServerConfigurationManager configuration;
        private readonly IFileSystem fileSystem;
        public IRequest Request { get; set; }

        public AlbumDeleteService(ILibraryManager library, IServerConfigurationManager configuration, IFileSystem fileSystem)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        }

        public async Task<object> Post(DeleteImmichAlbum request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!request.Confirm || !request.ConfirmContents)
                throw new ArgumentException("Confirm deleting the saved album and its plugin-managed Emby content.");
            var id = ImmichService.ParseAlbumIds(request.AlbumId).Single();
            if (!ImmichService.ExportGate.Wait(0)) throw new InvalidOperationException("Wait for the active operation before deleting an album.");
            try
            {
                Plugin.Instance.SettingsLock.BeginOperation(true);
                var settings = Plugin.Instance.ReadSettings();
                if (!Ids(settings.AlbumIds).Concat(Ids(settings.DirectAlbumIds)).Concat(Ids(settings.DisabledAlbumIds)).Contains(id))
                    throw new ArgumentException("The album is no longer in the saved album list. Reload settings.");
                settings.AlbumIds = Without(settings.AlbumIds, id);
                settings.DirectAlbumIds = Without(settings.DirectAlbumIds, id);
                settings.DisabledAlbumIds = string.Join(", ", Ids(settings.DisabledAlbumIds).Append(id).Distinct());
                settings.EnableNativeDirect = !string.IsNullOrWhiteSpace(settings.DirectAlbumIds);
                if (string.IsNullOrWhiteSpace(settings.AlbumIds)) settings.ExportRefreshInterval = "Disabled";
                Plugin.Instance.SaveSettings(settings);
                var missing = await new CreatedLibraries(configuration.ApplicationPaths).DeleteAlbumAsync(library, id, settings,
                    Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums"), async (path, token) =>
                    {
                        var physical = await AlbumIndex.ScanAsync(library, fileSystem, path, token).ConfigureAwait(false);
                        var items = library.GetItemList(new InternalItemsQuery
                        { Parent = physical, Recursive = false, GroupByPresentationUniqueKey = true });
                        if (items.Any(item => item.Path != null &&
                            (string.Equals(Path.GetFileName(item.Path), id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                            Path.GetFileName(item.Path).EndsWith(" - " + id.ToString("D"), StringComparison.OrdinalIgnoreCase))))
                            throw new InvalidOperationException("The album remains in Emby's index after scanning. It stays disabled; check the server log and retry deletion.");
                    }, Request.CancellationToken).ConfigureAwait(false);
                settings.DisabledAlbumIds = Without(settings.DisabledAlbumIds, id);
                Plugin.Instance.SaveSettings(settings);
                var response = ImmichService.ToResponse(Plugin.Instance.ReadSettings());
                response.ResetMessage = "Album removed from the saved list; available plugin-managed content was cleaned. Immich originals were not changed." +
                    (missing == 0 ? "" : " " + CreatedLibraries.MissingContentsMessage(missing));
                return response;
            }
            finally { ImmichService.ExportGate.Release(); }
        }

        private static Guid[] Ids(string value) => string.IsNullOrWhiteSpace(value) ? Array.Empty<Guid>() : ImmichService.ParseAlbumIds(value).ToArray();
        private static string Without(string value, Guid id) => string.Join(", ", Ids(value).Where(item => item != id));
    }
}
