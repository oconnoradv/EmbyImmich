using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Entities;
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
            var ownership = new CreatedLibraries(configuration.ApplicationPaths);
            var directPath = Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums");
            var legacy = FindLegacyLibraryNames(library.GetVirtualFolders(), ownership.Read(), settings, directPath);
            var direct = legacy.Length == 0 ?
                DirectCatalog.FindLibrary(library, directPath, settings.DirectLibraryName, ownership) : null;
            if (direct != null && !string.Equals(direct.Name, ImmichGallery.Name, StringComparison.OrdinalIgnoreCase))
                direct = null;
            var exportPath = !string.IsNullOrWhiteSpace(settings.OutputRoot) && Path.IsPathRooted(settings.OutputRoot) ?
                Path.Combine(Path.GetFullPath(settings.OutputRoot), "albums") : null;
            var exportReady = direct != null && exportPath != null &&
                direct.Locations.Any(path => ImmichGallery.SamePath(path, exportPath)) &&
                ownership.Owns("Export", direct, exportPath);
            var result = Plugin.Instance.Runtime.ReadSetup(settings, exportReady, direct != null);
            result.LegacyLibraryNames = legacy;
            result.DirectLibraryId = direct?.ItemId;
            result.ExportLibraryId = exportReady ? direct.ItemId : null;
            return result;
        }

        internal static string[] FindLegacyLibraryNames(IEnumerable<VirtualFolderInfo> folders,
            IEnumerable<CreatedLibrary> records, ImmichConfiguration settings, string directPath)
        {
            var receipts = records.ToArray();
            var exportPath = !string.IsNullOrWhiteSpace(settings.OutputRoot) && Path.IsPathRooted(settings.OutputRoot)
                ? Path.Combine(Path.GetFullPath(settings.OutputRoot), "albums") : null;
            return folders.Where(folder =>
            {
                if (folder.Locations == null || folder.Locations.Length != 1) return false;
                var location = folder.Locations[0];
                if (string.IsNullOrWhiteSpace(location) || !Path.IsPathRooted(location)) return false;
                var recorded = receipts.Any(entry => entry.ItemId == folder.ItemId &&
                    SamePath(entry.Path, location));
                var direct = SamePath(location, directPath) &&
                    (string.Equals(folder.Name, settings.DirectLibraryName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(folder.Name, ImmichLibraryNames.DefaultDirect, StringComparison.OrdinalIgnoreCase));
                var export = exportPath != null && SamePath(location, exportPath) &&
                    (string.Equals(folder.Name, settings.ExportLibraryName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(folder.Name, ImmichLibraryNames.DefaultExport, StringComparison.OrdinalIgnoreCase));
                return recorded || direct || export;
            }).Select(folder => folder.Name).Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static bool SamePath(string first, string second) =>
            !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
            ExportLibraryService.Covers(first, second) && ExportLibraryService.Covers(second, first);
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
                var artworkMessage = "";
                try
                {
                    outcome = await CompleteCleanupAsync(
                        () => new CreatedLibraries(configuration.ApplicationPaths).ResetAsync(library, dropContents,
                            Request.CancellationToken, Plugin.Instance.ReadSettings(),
                            System.IO.Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums")),
                        cleaned =>
                        {
                            if (!preserveSettings) return;
                            artworkMessage = Plugin.Instance.ResetLibrarySettings(library);
                        }).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    throw new InvalidOperationException("Cleanup did not finish; some libraries or managed content may already have been removed. Check saved selections." +
                        (preserveSettings ? " Scheduled Export remains paused." : "") + " Check the result before retrying. " + error.Message, error);
                }
                if (!preserveSettings)
                {
                    try { artworkMessage = Plugin.Instance.ResetSettings(library); }
                    catch (Exception error)
                    {
                        throw new InvalidOperationException("Library cleanup finished, but factory reset could not remove all plugin settings. " +
                            "Some settings may already have been removed. Check filesystem permissions and retry. " + error.Message, error);
                    }
                }
                var result = ImmichService.ToResponse(Plugin.Instance.ReadSettings());
                result.ResetMessage = outcome.Message + (preserveSettings ?
                    " Library, album and directory selections were cleared; the Immich connection, keys and personal eligibility were preserved." +
                    " Scheduled Export is disabled until reconfigured." :
                    " Plugin settings and personal keys were cleared. Retained managed content and ownership records were not deleted.") +
                    artworkMessage + " Empty verified personal directories were removed; nonempty directories and ownership records were retained. " +
                    "Emby-managed image cache bytes may remain; reset is not secure media erasure.";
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

        internal static void ClearLibrarySelections(ImmichConfiguration settings)
        {
            settings.AlbumIds = "";
            settings.DirectAlbumIds = "";
            settings.DisabledAlbumIds = "";
            settings.AlbumNames = new System.Collections.Generic.List<ImmichAlbumName>();
            settings.OutputRoot = null;
            settings.EnableNativeDirect = false;
            settings.ExportRefreshInterval = "Disabled";
            settings.ExportScheduleNextAt = null;
            settings.ExportScheduleMessage = null;
            settings.ExportScheduleOwner = 0;
        }
    }
}
