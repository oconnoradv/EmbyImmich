using System;
using System.Linq;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyImmich
{
    [Route("/EmbyImmich/Setup", "GET")]
    [Authenticated(Roles = "Admin")]
    public sealed class GetImmichSetup : IReturn<SetupStatus> { }

    [Route("/EmbyImmich/Settings/Reset", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class ResetImmichSettings : IReturn<ImmichSettingsResponse>
    {
        public bool Confirm { get; set; }
        public bool ConfirmLibraries { get; set; }
        public bool DropContents { get; set; }
    }

    [Route("/EmbyImmich/Libraries/Reset", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class ResetImmichLibraries : IReturn<ImmichSettingsResponse>
    {
        public bool Confirm { get; set; }
        public bool ConfirmLibraries { get; set; }
        public bool DropContents { get; set; }
    }

    public sealed class SetupService : IService, IRequiresRequest
    {
        private readonly ILibraryManager library;
        private readonly IServerConfigurationManager configuration;
        public IRequest Request { get; set; }
        public SetupService(ILibraryManager library, IServerConfigurationManager configuration)
        {
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        }
        public object Get(GetImmichSetup request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            var settings = Plugin.Instance.ReadSettings();
            var direct = DirectCatalog.FindLibrary(library,
                System.IO.Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums"),
                settings.DirectLibraryName, new CreatedLibraries(configuration.ApplicationPaths));
            var exportReady = new ExportLibraryService(library).IsReadyForRoot(settings.OutputRoot);
            var result = Plugin.Instance.Runtime.ReadSetup(settings, exportReady, direct != null);
            result.DirectLibraryId = direct?.ItemId;
            result.ExportLibraryId = exportReady ? library.GetVirtualFolders()
                .Single(folder => folder.Locations != null &&
                    ExportLibraryService.IsMixed(folder.CollectionType) && folder.LibraryOptions?.EnablePhotos == true &&
                    !folder.LibraryOptions.CollapseSingleItemFolders &&
                    folder.Locations.Any(location => ExportLibraryService.Covers(location,
                        System.IO.Path.Combine(settings.OutputRoot, "albums")))).ItemId : null;
            return result;
        }
        public System.Threading.Tasks.Task<object> Post(ResetImmichSettings request) =>
            ResetAsync(request.Confirm, request.ConfirmLibraries, request.DropContents, false);

        public System.Threading.Tasks.Task<object> Post(ResetImmichLibraries request) =>
            ResetAsync(request.Confirm, request.ConfirmLibraries, request.DropContents, true);

        private async System.Threading.Tasks.Task<object> ResetAsync(bool confirm, bool confirmLibraries, bool dropContents, bool preserveSettings)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!confirm || !confirmLibraries)
                throw new ArgumentException("Check the required verification checkbox before resetting settings and plugin-created Emby libraries. Reload settings if using an older page.");
            if (!ImmichService.ExportGate.Wait(0)) throw new InvalidOperationException("Wait for the active refresh or settings operation before resetting.");
            try
            {
                Plugin.Instance.SettingsLock.BeginOperation(true);
                if (preserveSettings) Plugin.Instance.ResetLibraries();
                LibraryResetResult outcome;
                try
                {
                    outcome = await CompleteCleanupAsync(
                        () => new CreatedLibraries(configuration.ApplicationPaths).ResetAsync(library, dropContents,
                            Request.CancellationToken, Plugin.Instance.ReadSettings(),
                            System.IO.Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums")),
                        cleaned =>
                        {
                            if (!preserveSettings || !dropContents) return;
                            var settings = Plugin.Instance.ReadSettings();
                            ClearCleanedSelections(settings, cleaned);
                            Plugin.Instance.SaveSettings(settings);
                        }).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    throw new InvalidOperationException("Cleanup did not finish; some libraries or managed content may already have been removed. Check saved selections." +
                        (preserveSettings ? " Scheduled Export remains paused." : "") + " Check the result before retrying. " + error.Message, error);
                }
                if (!preserveSettings) Plugin.Instance.ResetSettings();
                var result = ImmichService.ToResponse(Plugin.Instance.ReadSettings());
                result.ResetMessage = outcome.Message + (preserveSettings ?
                    (dropContents ? " Selections associated with cleaned libraries were removed; other settings were preserved." : " Settings were preserved.") +
                    " Scheduled Export is paused until all selected libraries pass a manual refresh." : "");
                return result;
            }
            finally { ImmichService.ExportGate.Release(); }
        }

        internal static async System.Threading.Tasks.Task<LibraryResetResult> CompleteCleanupAsync(
            Func<System.Threading.Tasks.Task<LibraryResetResult>> cleanup, Action<LibraryResetResult> onSuccess)
        {
            var result = await cleanup().ConfigureAwait(false);
            onSuccess(result);
            return result;
        }

        internal static void ClearCleanedSelections(ImmichConfiguration settings, LibraryResetResult outcome)
        {
            if (outcome.CleanedKinds.Contains("Export"))
            {
                settings.AlbumIds = "";
                settings.ExportRefreshInterval = "Disabled";
            }
            if (outcome.CleanedKinds.Contains("Direct"))
            {
                settings.DirectAlbumIds = "";
                settings.EnableNativeDirect = false;
            }
            var disabled = string.IsNullOrWhiteSpace(settings.DisabledAlbumIds) ? Array.Empty<Guid>() :
                ImmichService.ParseAlbumIds(settings.DisabledAlbumIds).ToArray();
            settings.DisabledAlbumIds = string.Join(", ", disabled.Where(id => !outcome.CleanedAlbums.Contains(id)));
        }
    }
}
