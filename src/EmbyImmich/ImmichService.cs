using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyImmich
{
    [Route("/EmbyImmich/Albums", "GET")]
    [Authenticated(Roles = "Admin")]
    public sealed class GetImmichAlbums : IReturn<IReadOnlyList<ImmichAlbum>> { }

    [Route("/EmbyImmich/Connection", "GET")]
    [Authenticated(Roles = "Admin")]
    public sealed class TestImmichConnection : IReturn<ConnectionResult> { }

    public sealed class ConnectionResult
    {
        public int AlbumCount { get; set; }
    }
    [Route("/EmbyImmich/Library", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class CreateImmichLibrary : IReturn<LibraryCreationResult> { }

    [Route("/EmbyImmich/Export", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class ExportImmichAlbums : IReturn<ExportResult> { }

    [Route("/EmbyImmich/Managed/Preview", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class PreviewManagedExport : IReturn<ManagedPreview> { }

    [Route("/EmbyImmich/Managed/Apply", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class ApplyManagedExport : IReturn<ManagedResult>
    {
        public string Snapshot { get; set; }
        public bool RemoveMissing { get; set; }
        public string[] RemovalPaths { get; set; }
    }

    [Route("/EmbyImmich/Permissions", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class CheckImmichPermissions : IReturn<PermissionsResult> { }

    public sealed class PermissionsResult
    {
        public bool AssetSampled { get; set; }
        public int AlbumCount { get; set; }
        public int SampleCount { get; set; }
    }

    [Route("/EmbyImmich/Settings", "GET")]
    [Authenticated(Roles = "Admin")]
    public sealed class GetImmichSettings : IReturn<ImmichSettingsResponse> { }

    [Route("/EmbyImmich/ImageRisk/Acknowledge", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class AcknowledgeImmichImageRisk : IReturn<ImmichSettingsResponse>
    {
        public bool Understood { get; set; }
    }

    [Route("/EmbyImmich/Settings", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class SaveImmichSettings : IReturn<ImmichSettingsResponse>
    {
        public string ServerUrl { get; set; }
        public string ApiKey { get; set; }
        public bool AllowInsecureHttp { get; set; }
        public string OutputRoot { get; set; }
        public string AlbumIds { get; set; }
        public string DirectAlbumIds { get; set; }
        public string DisabledAlbumIds { get; set; }
        public bool ExportPhotos { get; set; } = true;
        public bool ExportVideos { get; set; } = true;
        public bool NormalizeExportVideos { get; set; } = true;
        public bool DisableAdminPreview { get; set; }
        public bool ShowSetupTools { get; set; }
        public bool EnableNativeDirect { get; set; }
        public string EmbyPublicUrl { get; set; }
        public string DirectLibraryName { get; set; }
        public string ExportLibraryName { get; set; }
        public string ExportRefreshInterval { get; set; } = "Disabled";
        public string ExportRefreshTime { get; set; } = "09:00";
        public int ExportRefreshDay { get; set; } = 1;
    }

    [Route("/EmbyImmich/Libraries/Names/Apply", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class ApplyImmichLibraryNames : IReturn<LibraryNamesResult> { }

    public sealed class LibraryNamesResult
    {
        public string Message { get; set; }
    }

    public sealed class ImmichSettingsResponse
    {
        public string ResetMessage { get; set; }
        public string BuildVersion { get; set; }
        public bool ImageRiskAcknowledged { get; set; }
        public string ServerUrl { get; set; }
        public bool HasApiKey { get; set; }
        public List<ImmichAlbumName> AlbumNames { get; set; }
        public bool AllowInsecureHttp { get; set; }
        public string OutputRoot { get; set; }
        public string AlbumIds { get; set; }
        public string DirectAlbumIds { get; set; }
        public string DisabledAlbumIds { get; set; }
        public bool ExportPhotos { get; set; }
        public bool ExportVideos { get; set; }
        public bool NormalizeExportVideos { get; set; }
        public bool DisableAdminPreview { get; set; }
        public bool ShowSetupTools { get; set; }
        public bool EnableNativeDirect { get; set; }
        public string EmbyPublicUrl { get; set; }
        public string DirectLibraryName { get; set; }
        public string ExportLibraryName { get; set; }
        public string ExportRefreshInterval { get; set; }
        public string ExportRefreshTime { get; set; }
        public int ExportRefreshDay { get; set; }
        public DateTimeOffset? ExportScheduleNextAt { get; set; }
    }

    public sealed class ExportResult
    {
        public int Files { get; set; }
        public int Updated { get; set; }
        public int Unchanged { get; set; }
        public int Conflicts { get; set; }
    }

    public sealed class ImmichService : IService, IRequiresRequest
    {
        internal static readonly SemaphoreSlim ExportGate = new SemaphoreSlim(1, 1);
        private readonly MediaBrowser.Controller.Library.IUserManager users;
        private readonly IAuthorizationContext authorization;
        private readonly ILibraryManager library;
        private readonly IServerConfigurationManager configuration;
        private readonly IServerApplicationHost host;
        public ImmichService(MediaBrowser.Controller.Library.IUserManager users, IAuthorizationContext authorization,
            ILibraryManager library, IServerConfigurationManager configuration, IServerApplicationHost host)
        {
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            this.host = host ?? throw new ArgumentNullException(nameof(host));
        }
        public IRequest Request { get; set; }

        public async Task<object> Get(GetImmichAlbums request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            var config = Plugin.Instance.ReadSettings();
            using (var client = CreateClient(config))
            {
                var albums = await client.GetAlbumsAsync(Request.CancellationToken).ConfigureAwait(false);
                Plugin.Instance.UpdateAlbumNames(config, albums);
                return albums;
            }
        }
        public async Task<object> Get(TestImmichConnection request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!await ExportGate.WaitAsync(0, Request.CancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Wait for the active refresh or settings operation before testing the connection.");
            try
            {
                var config = Plugin.Instance.ReadSettings();
                Plugin.Instance.Runtime.RecordConnection(config, false);
                using (var client = CreateClient(config))
                {
                    var count = (await client.GetAlbumsAsync(Request.CancellationToken).ConfigureAwait(false)).Count;
                    Plugin.Instance.Runtime.RecordConnection(config);
                    return new ConnectionResult { AlbumCount = count };
                }
            }
            finally { ExportGate.Release(); }
        }

        public async Task<object> Post(CheckImmichPermissions request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!await ExportGate.WaitAsync(0, Request.CancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Wait for the active refresh or settings operation before checking album permissions.");
            try
            {
                var config = Plugin.Instance.ReadSettings();
                Plugin.Instance.Runtime.RecordPermissions(config, false);
                var ids = new HashSet<Guid>();
                if (!string.IsNullOrWhiteSpace(config.AlbumIds)) ids.UnionWith(ParseAlbumIds(config.AlbumIds));
                if (!string.IsNullOrWhiteSpace(config.DirectAlbumIds)) ids.UnionWith(ParseAlbumIds(config.DirectAlbumIds));
                if (ids.Count == 0) throw new InvalidOperationException("Select and save at least one album before checking permissions.");
                using (var client = CreateClient(config))
                {
                    var albums = await client.GetAlbumsAsync(Request.CancellationToken).ConfigureAwait(false);
                    var directIds = string.IsNullOrWhiteSpace(config.DirectAlbumIds) ? Array.Empty<Guid>() : ParseAlbumIds(config.DirectAlbumIds);
                    var samples = 0;
                    foreach (var id in ids)
                    {
                        var album = albums.SingleOrDefault(item => item.Id == id)
                            ?? throw new InvalidOperationException("A selected album is unavailable to the Immich account.");
                        var assets = await client.GetAlbumAssetsAsync(album, Request.CancellationToken).ConfigureAwait(false);
                        foreach (var asset in assets.Where(asset => directIds.Contains(id) ||
                            asset.Type == "IMAGE" && config.ExportPhotos || asset.Type == "VIDEO" && config.ExportVideos)
                            .GroupBy(asset => asset.Type).Select(group => group.First()))
                        {
                            await client.CheckAssetReadAndDownloadAsync(asset.Id, Request.CancellationToken,
                                directIds.Contains(id) && asset.Type == "IMAGE").ConfigureAwait(false);
                            samples++;
                        }
                    }
                    if (samples == 0) throw new InvalidOperationException("No selected photos or videos are available to verify download permissions.");
                    Plugin.Instance.Runtime.RecordPermissions(config);
                    return new PermissionsResult { AssetSampled = true, AlbumCount = ids.Count, SampleCount = samples };
                }
            }
            finally { ExportGate.Release(); }
        }

        public object Get(GetImmichSettings request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            return ToResponse(Plugin.Instance.ReadSettings());
        }

        public object Post(AcknowledgeImmichImageRisk request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            var owner = authorization.GetAuthorizationInfo(Request)?.UserId ?? 0;
            var user = owner > 0 ? users.GetUserById(owner) : null;
            var policy = user == null ? null : users.GetUserPolicy(user);
            if (policy == null || !policy.IsAdministrator || policy.IsDisabled)
                throw new UnauthorizedAccessException("An identified active administrator must acknowledge the image exposure.");
            if (request == null || !request.Understood)
                throw new ArgumentException("Confirm that you understand the cached-image exposure.");
            if (!ExportGate.Wait(0)) throw new InvalidOperationException("Wait for the active refresh or settings operation.");
            try
            {
                Plugin.Instance.AcknowledgeImageRisk();
                return ToResponse(Plugin.Instance.ReadSettings());
            }
            finally { ExportGate.Release(); }
        }

        public async Task<object> Post(SaveImmichSettings request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!ExportGate.Wait(0)) throw new InvalidOperationException("An export is already running.");
            try
            {
                var existing = Plugin.Instance.ReadSettings();
                RequireAlbumSelectionAcknowledgement(existing, request);
                var owner = existing.ExportScheduleOwner;
                if (request.ExportRefreshInterval != "Disabled")
                {
                    owner = authorization.GetAuthorizationInfo(Request)?.UserId ?? 0;
                    var user = owner > 0 ? users.GetUserById(owner) : null;
                    var policy = user == null ? null : users.GetUserPolicy(user);
                    if (policy == null || !policy.IsAdministrator || policy.IsDisabled)
                        throw new UnauthorizedAccessException("An identified active administrator must save the Export schedule.");
                }
                Plugin.Instance.SettingsLock.BeginOperation(true);
                Plugin.Instance.SaveSettings(new ImmichConfiguration
                {
                    ServerUrl = request.ServerUrl,
                    ApiKey = request.ApiKey,
                    AllowInsecureHttp = request.AllowInsecureHttp,
                    OutputRoot = request.OutputRoot,
                    AlbumIds = request.AlbumIds,
                    DirectAlbumIds = request.DirectAlbumIds,
                    DisabledAlbumIds = request.DisabledAlbumIds,
                    ExportPhotos = request.ExportPhotos,
                    ExportVideos = request.ExportVideos,
                    NormalizeExportVideos = request.NormalizeExportVideos,
                    DisableAdminPreview = request.DisableAdminPreview,
                    ShowSetupTools = request.ShowSetupTools,
                    EnableNativeDirect = !string.IsNullOrWhiteSpace(request.DirectAlbumIds),
                    EmbyPublicUrl = request.EmbyPublicUrl,
                    DirectLibraryName = request.DirectLibraryName ?? existing.DirectLibraryName,
                    ExportLibraryName = request.ExportLibraryName ?? existing.ExportLibraryName,
                    ExportRefreshInterval = request.ExportRefreshInterval,
                    ExportRefreshTime = request.ExportRefreshTime,
                    ExportRefreshDay = request.ExportRefreshDay,
                    ExportScheduleOwner = owner
                });
                var saved = Plugin.Instance.ReadSettings();
                if (!string.Equals(existing.DirectLibraryName, saved.DirectLibraryName, StringComparison.Ordinal) ||
                    !string.Equals(existing.ExportLibraryName, saved.ExportLibraryName, StringComparison.Ordinal))
                {
                    try { await ApplyLibraryNamesAsync(saved).ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        throw new InvalidOperationException("Settings were saved, but library names were not fully applied. " +
                            "One library may already have been renamed. Check Emby's library configuration and retry Apply library names. " + error.Message, error);
                    }
                }
                return ToResponse(saved);
            }
            finally { ExportGate.Release(); }
        }

        public async Task<object> Post(ApplyImmichLibraryNames request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!await ExportGate.WaitAsync(0, Request.CancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Wait for the active operation before applying library names.");
            try
            {
                Plugin.Instance.SettingsLock.BeginOperation(true);
                try { await ApplyLibraryNamesAsync(Plugin.Instance.ReadSettings()).ConfigureAwait(false); }
                catch (Exception error)
                {
                    throw new InvalidOperationException("Library names were not fully applied; one library may already have been renamed. Check Emby's library configuration and retry. " + error.Message, error);
                }
                return new LibraryNamesResult { Message = "Existing plugin-owned library names were applied and verified. Libraries not yet created will use the saved names." };
            }
            finally { ExportGate.Release(); }
        }

        private Task ApplyLibraryNamesAsync(ImmichConfiguration settings)
        {
            var token = authorization.GetAuthorizationInfo(Request)?.Token;
            var renamer = new LibraryRenamer(library, new CreatedLibraries(configuration.ApplicationPaths),
                (id, name, cancellation) => LibraryRenamer.RenameViaEmbyAsync(host, token, id, name, cancellation), users);
            return renamer.ReconcileAsync(settings, Path.Combine(DirectCatalog.GetRoot(configuration.ApplicationPaths), "albums"),
                Request.CancellationToken);
        }

        public async Task<object> Post(ExportImmichAlbums request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!await ExportGate.WaitAsync(0, Request.CancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("An export is already running.");
            try
            {
                var config = Plugin.Instance.ReadSettings();
                ImageRisk.RequireAcknowledgement(config);
                Plugin.Instance.SettingsLock.BeginOperation(false);
                var selected = ParseAlbumIds(config.AlbumIds);
                if (!config.ExportPhotos && !config.ExportVideos)
                    throw new ArgumentException("Select photos, videos, or both for export.");
                if (config.ExportVideos)
                    throw new InvalidOperationException("Video imports require conversion review. Use Refresh Export Channel.");
                using (var client = CreateClient(config))
                {
                    var managed = new ManagedExport(client, config.OutputRoot);
                    managed.EnsureInitialized();
                    var preview = await managed.PreviewAsync(selected, config.ExportPhotos, config.ExportVideos, Request.CancellationToken).ConfigureAwait(false);
                    var result = await managed.ApplyAsync(selected, config.ExportPhotos, config.ExportVideos, preview.Snapshot,
                        false, null, Request.CancellationToken).ConfigureAwait(false);
                    return new ExportResult { Files = result.Added, Updated = result.Updated,
                        Unchanged = result.Unchanged, Conflicts = result.Conflicts };
                }
            }
            finally { ExportGate.Release(); }
        }

        public async Task<object> Post(PreviewManagedExport request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!await ExportGate.WaitAsync(0, Request.CancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("An export is already running.");
            try
            {
                var config = Plugin.Instance.ReadSettings();
                using (var client = CreateClient(config))
                    return await new ManagedExport(client, config.OutputRoot).PreviewAsync(
                        ParseOptionalAlbumIds(config.AlbumIds), config.ExportPhotos, config.ExportVideos, Request.CancellationToken).ConfigureAwait(false);
            }
            finally { ExportGate.Release(); }
        }

        public async Task<object> Post(ApplyManagedExport request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (!await ExportGate.WaitAsync(0, Request.CancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("An export is already running.");
            try
            {
                var config = Plugin.Instance.ReadSettings();
                ImageRisk.RequireAcknowledgement(config);
                Plugin.Instance.SettingsLock.BeginOperation(request.RemoveMissing);
                if (config.ExportVideos)
                    throw new InvalidOperationException("Video imports require conversion review. Use the reviewed refresh operation.");
                using (var client = CreateClient(config))
                    return await new ManagedExport(client, config.OutputRoot).ApplyAsync(
                        ParseOptionalAlbumIds(config.AlbumIds), config.ExportPhotos, config.ExportVideos,
                        request.Snapshot, request.RemoveMissing, request.RemovalPaths, Request.CancellationToken).ConfigureAwait(false);
            }
            finally { ExportGate.Release(); }
        }

        private static IReadOnlyCollection<Guid> ParseOptionalAlbumIds(string value) =>
            string.IsNullOrWhiteSpace(value) ? Array.Empty<Guid>() : ParseAlbumIds(value);

        internal static void RequireAlbumSelectionAcknowledgement(ImmichConfiguration existing, SaveImmichSettings request)
        {
            if (ImageRisk.IsAcknowledged(existing)) return;
            var exports = ParseOptionalAlbumIds(existing.AlbumIds);
            var direct = ParseOptionalAlbumIds(existing.DirectAlbumIds);
            var known = exports.Concat(direct).Concat(ParseOptionalAlbumIds(existing.DisabledAlbumIds));
            if (ParseOptionalAlbumIds(request.AlbumIds).Except(exports).Any() ||
                ParseOptionalAlbumIds(request.DirectAlbumIds).Except(direct).Any() ||
                ParseOptionalAlbumIds(request.DisabledAlbumIds).Except(known).Any())
                ImageRisk.RequireAcknowledgement(existing);
        }

        internal static IReadOnlyCollection<Guid> ParseAlbumIds(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Select one or more album IDs.");
            var ids = new List<Guid>();
            foreach (var part in value.Split(','))
            {
                Guid id;
                if (!Guid.TryParse(part.Trim(), out id) || id == Guid.Empty || ids.Contains(id))
                    throw new ArgumentException("Album IDs must be distinct UUIDs separated by commas.");
                ids.Add(id);
            }
            return ids;
        }

        private static ImmichClient CreateClient(ImmichConfiguration config) =>
            CreateClient(config.ServerUrl, config.ApiKey, config.AllowInsecureHttp);

        internal static ImmichSettingsResponse ToResponse(ImmichConfiguration value) => new ImmichSettingsResponse
        {
            BuildVersion = typeof(Plugin).Assembly.GetName().Version.ToString(),
            ImageRiskAcknowledged = ImageRisk.IsAcknowledged(value),
            ServerUrl = value.ServerUrl,
            HasApiKey = !string.IsNullOrEmpty(value.ApiKey),
            AllowInsecureHttp = value.AllowInsecureHttp,
            OutputRoot = value.OutputRoot,
            AlbumIds = value.AlbumIds,
            DirectAlbumIds = value.DirectAlbumIds,
            DisabledAlbumIds = value.DisabledAlbumIds,
            AlbumNames = value.AlbumNames,
            ExportPhotos = value.ExportPhotos,
            ExportVideos = value.ExportVideos,
            NormalizeExportVideos = value.NormalizeExportVideos,
            DisableAdminPreview = value.DisableAdminPreview,
            ShowSetupTools = value.ShowSetupTools,
            EnableNativeDirect = value.EnableNativeDirect,
            EmbyPublicUrl = value.EmbyPublicUrl,
            DirectLibraryName = value.DirectLibraryName,
            ExportLibraryName = value.ExportLibraryName,
            ExportRefreshInterval = value.ExportRefreshInterval,
            ExportRefreshTime = value.ExportRefreshTime,
            ExportRefreshDay = value.ExportRefreshDay,
            ExportScheduleNextAt = value.ExportScheduleNextAt
        };

        private static ImmichClient CreateClient(string server, string apiKey, bool allowHttp)
        {
            Uri uri;
            if (!Uri.TryCreate(server, UriKind.Absolute, out uri))
                throw new ArgumentException("Specify an absolute Immich server URL.");
            return new ImmichClient(uri, apiKey, allowHttp);
        }
    }
}
