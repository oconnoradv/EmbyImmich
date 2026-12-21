using System;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.IO;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.MediaEncoding;

namespace EmbyImmich
{
    [Route("/EmbyImmich/Refresh/Status", "GET")]
    [Authenticated(Roles = "Admin")]
    public sealed class GetImmichRefreshStatus : IReturn<RefreshStatus> { }

    [Route("/EmbyImmich/Refresh/Start", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class StartImmichRefresh : IReturn<RefreshStatus>
    {
        public string Operation { get; set; }
        public string Snapshot { get; set; }
        public bool RemoveMissing { get; set; }
        public string[] RemovalPaths { get; set; }
    }

    [Route("/EmbyImmich/Refresh/Cancel", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class CancelImmichRefresh : IReturn<RefreshStatus>
    {
        public string Id { get; set; }
    }

    [Route("/EmbyImmich/Refresh/ConversionDecision", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class DecideImmichConversions : IReturn<RefreshStatus>
    {
        public string ReviewId { get; set; }
        public bool Approve { get; set; }
    }

    [Route("/EmbyImmich/Conversion/Start", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class StartImmichConversions : IReturn<RefreshStatus> { }

    [Route("/EmbyImmich/Conversion/Cancel", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class CancelImmichConversions : IReturn<RefreshStatus>
    {
        public string Id { get; set; }
    }

    public sealed class RefreshJobService : IService, IRequiresRequest
    {
        private readonly IUserManager users;
        private readonly IAuthorizationContext authorization;
        private readonly ILibraryManager library;
        private readonly IFileSystem fileSystem;
        private readonly IServerConfigurationManager configuration;
        private readonly IServerApplicationHost serverHost;
        private readonly DirectMediaVerification verification;
        private readonly VideoNormalizer normalizer;
        private readonly VideoThumbnailImages videoThumbnails;
        public IRequest Request { get; set; }

        public RefreshJobService(IUserManager users, IAuthorizationContext authorization, ILibraryManager library,
            IFileSystem fileSystem, IServerConfigurationManager configuration, IServerApplicationHost serverHost,
            IProviderManager providers, IImageProcessor images, IMediaSourceManager media, IItemRepository repository, IFfmpegManager ffmpeg)
        {
            this.users = users ?? throw new ArgumentNullException(nameof(users));
            this.authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
            this.library = library ?? throw new ArgumentNullException(nameof(library));
            this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            this.serverHost = serverHost ?? throw new ArgumentNullException(nameof(serverHost));
            verification = new DirectMediaVerification(library, users, configuration, providers, images, media, repository, fileSystem);
            normalizer = new VideoNormalizer(ffmpeg, media);
            videoThumbnails = new VideoThumbnailImages(library, providers, fileSystem);
        }

        public object Get(GetImmichRefreshStatus request)
        {
            RequireRequest();
            var status = Plugin.Instance.Jobs.Read();
            var config = Plugin.Instance.ReadSettings();
            var retained = Plugin.Instance.Runtime.ReadRefresh(config);
            if (status.ExportStatus != null && retained.ExportStatus != null && status.ExportStatus.Id == retained.ExportStatus.Id)
                status.ExportStatus.SetupField = retained.ExportStatus.SetupField;
            if (status.DirectStatus != null && retained.DirectStatus != null && status.DirectStatus.Id == retained.DirectStatus.Id)
                status.DirectStatus.SetupField = retained.DirectStatus.SetupField;
            var latest = status.Operation == "Direct" ? retained.DirectStatus : retained.ExportStatus;
            if (latest != null && latest.Id == status.Id) status.SetupField = latest.SetupField;
            status.ExportScheduleNextAt = config.ExportScheduleNextAt;
            status.ExportScheduleMessage = config.ExportScheduleMessage;
            status.ConversionStatus = Plugin.Instance.ConversionJobs.Read().Copy(false);
            status.ConversionPaused = Plugin.Instance.Runtime.IsConversionPaused(config);
            var owner = authorization.GetAuthorizationInfo(Request)?.UserId ?? 0;
            status.CanResume = status.Operation != null && Plugin.Instance.Checkpoints.HasPending(config, status.Operation, owner);
            if (status.ExportStatus != null) status.ExportStatus.CanResume = Plugin.Instance.Checkpoints.HasPending(config, "Export", owner);
            if (status.DirectStatus != null) status.DirectStatus.CanResume = Plugin.Instance.Checkpoints.HasPending(config, "Direct", owner);
            return status;
        }

        public object Post(CancelImmichRefresh request)
        {
            RequireRequest();
            var owner = authorization.GetAuthorizationInfo(Request)?.UserId ?? 0;
            var user = owner > 0 ? users.GetUserById(owner) : null;
            var policy = user == null ? null : users.GetUserPolicy(user);
            if (policy == null || !policy.IsAdministrator || policy.IsDisabled)
                throw new UnauthorizedAccessException("An active administrator is required to cancel a refresh.");
            return Plugin.Instance.Jobs.Cancel(request.Id);
        }

        public object Post(DecideImmichConversions request)
        {
            RequireRequest();
            var owner = authorization.GetAuthorizationInfo(Request)?.UserId ?? 0;
            var user = owner > 0 ? users.GetUserById(owner) : null;
            var policy = user == null ? null : users.GetUserPolicy(user);
            if (policy == null || !policy.IsAdministrator || policy.IsDisabled)
                throw new UnauthorizedAccessException("An active administrator is required to decide conversion.");
            Plugin.Instance.Jobs.DecideConversions(request.ReviewId, request.Approve);
            return Plugin.Instance.Jobs.Read();
        }

        public async Task<object> Post(StartImmichConversions request)
        {
            RequireActiveAdministrator();
            if (!await TryStartConversionsAsync(true).ConfigureAwait(false))
                throw new InvalidOperationException("No approved conversion work is ready, or another operation is running.");
            return Plugin.Instance.ConversionJobs.Read();
        }

        public object Post(CancelImmichConversions request)
        {
            RequireActiveAdministrator();
            return Plugin.Instance.ConversionJobs.Cancel(request.Id);
        }

        private void RequireActiveAdministrator()
        {
            RequireRequest();
            var owner = authorization.GetAuthorizationInfo(Request)?.UserId ?? 0;
            var user = owner > 0 ? users.GetUserById(owner) : null;
            var policy = user == null ? null : users.GetUserPolicy(user);
            if (policy == null || !policy.IsAdministrator || policy.IsDisabled)
                throw new UnauthorizedAccessException("An active administrator is required.");
        }

        internal async Task<bool> TryStartConversionsAsync(bool manual)
        {
            var config = Plugin.Instance.ReadSettings();
            if (string.IsNullOrWhiteSpace(config.OutputRoot) || string.IsNullOrWhiteSpace(config.ServerUrl) ||
                string.IsNullOrWhiteSpace(config.ApiKey) || Plugin.Instance.Runtime.AreLibrariesReset(config))
                return false;
            var exportStatus = Plugin.Instance.Jobs.Read().ExportStatus;
            if (exportStatus == null || (exportStatus.State != "Completed" && exportStatus.State != "Partial") ||
                exportStatus.Conflicts != 0)
                return false;
            var selected = config.ExportVideos && !string.IsNullOrWhiteSpace(config.AlbumIds) ?
                ImmichService.ParseAlbumIds(config.AlbumIds) : Array.Empty<Guid>();
            var previous = Plugin.Instance.ConversionJobs.Read();
            if (!manual && (Plugin.Instance.Runtime.IsConversionPaused(config) || previous.State == "Failed"))
                return false;
            if (!ImmichService.ExportGate.Wait(0)) return false;
            bool pending;
            try
            {
                using (var client = new ImmichClient(new Uri(config.ServerUrl), config.ApiKey, config.AllowInsecureHttp))
                {
                    var managed = new ManagedExport(client, config.OutputRoot);
                    pending = managed.IsInitialized && await managed.HasPendingVideoConversionWorkAsync(
                        System.Threading.CancellationToken.None, selected).ConfigureAwait(false);
                }
            }
            finally { ImmichService.ExportGate.Release(); }
            if (!pending && !manual) return false;
            Plugin.Instance.ConversionJobs.Start("Conversion", () =>
            {
                var current = Plugin.Instance.ReadSettings();
                if (!RuntimeStateStore.SameBinding(config, current))
                    throw new InvalidOperationException("Export settings changed before conversion could start.");
                RequireUnchangedConversionSource(exportStatus, Plugin.Instance.Jobs.Read().ExportStatus);
                return current.ApiKey;
            }, async (progress, token) =>
            {
                using (var client = new ImmichClient(new Uri(config.ServerUrl), config.ApiKey, config.AllowInsecureHttp))
                {
                    var managed = new ManagedExport(client, config.OutputRoot, progress);
                    await VideoConversionBatch.RunAsync(managed, async (input, output, report, cancellation) =>
                        {
                            var result = await normalizer.NormalizeAsync(input, output, report, cancellation).ConfigureAwait(false);
                            report(result.Summary);
                        }, cancellation => AlbumIndex.ScanAsync(library, fileSystem,
                            System.IO.Path.Combine(config.OutputRoot, "albums"), cancellation),
                        progress, token, selected).ConfigureAwait(false);
                }
            }, manual ? "Manual" : "Automatic");
            return true;
        }

        internal static void RequireUnchangedConversionSource(RefreshStatus expected, RefreshStatus current)
        {
            if (expected == null || current == null || string.IsNullOrEmpty(expected.Id) ||
                expected.Id != current.Id || (current.State != "Completed" && current.State != "Partial") ||
                current.Conflicts != 0)
                throw new InvalidOperationException("Export status changed before conversion could start. Refresh Export and retry.");
        }

        public object Post(StartImmichRefresh request)
        {
            RequireRequest();
            var owner = authorization.GetAuthorizationInfo(Request)?.UserId ?? 0;
            return StartForOwner(request, owner);
        }

        internal RefreshStatus StartForOwner(StartImmichRefresh request, long owner, bool scheduled = false)
        {
            if (request.Operation != "Export" && request.Operation != "Apply" && request.Operation != "Direct" && request.Operation != "Both")
                throw new ArgumentException("Choose Export, Apply, Direct, or Both refresh.");
            if (scheduled && request.Operation != "Export")
                throw new ArgumentException("Schedules may only run Export without removal.");
            var config = Plugin.Instance.ReadSettings();
            ImageRisk.RequireAcknowledgement(config);
            var operation = request.Operation;
            var snapshot = request.Snapshot;
            var remove = request.RemoveMissing;
            var paths = (request.RemovalPaths ?? Array.Empty<string>()).ToArray();
            if (operation != "Apply" && (remove || paths.Length != 0))
                throw new ArgumentException("Only a reviewed managed refresh may request removal.");
            if (operation == "Apply" && string.IsNullOrEmpty(snapshot))
                throw new ArgumentException("Review managed refresh before applying it.");
            var user = owner > 0 ? users.GetUserById(owner) : null;
            var policy = user == null ? null : users.GetUserPolicy(user);
            if (policy == null || !policy.IsAdministrator || policy.IsDisabled)
                throw new UnauthorizedAccessException("An identified active Emby administrator is required for refresh.");
            if (operation == "Direct" || operation == "Both")
                DirectCatalog.RequireAdministrator(users, owner);
            string Prepare()
            {
                config = Plugin.Instance.ReadSettings();
                ImageRisk.RequireAcknowledgement(config);
                Plugin.Instance.SettingsLock.BeginOperation(operation == "Apply" && remove);
                if (scheduled && Plugin.Instance.Runtime.IsSchedulePaused(config))
                    throw new InvalidOperationException("Scheduled Export is paused until an administrator resumes or rebuilds the libraries.");
                if (operation == "Both")
                {
                    if (!config.EnableNativeDirect || string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.ApiKey))
                        throw new InvalidOperationException("Configure Immich and enable both channels before refreshing both.");
                    ExportPaths.ValidateRoot(config.OutputRoot, false);
                }
                if (operation == "Direct" || operation == "Both")
                {
                    ImmichService.ParseAlbumIds(config.DirectAlbumIds);
                    if (!string.IsNullOrWhiteSpace(config.EmbyPublicUrl)) EmbyLoopbackUrl.Validate(config.EmbyPublicUrl);
                }
                if (operation != "Direct")
                {
                    if (!config.ExportPhotos && !config.ExportVideos)
                        throw new ArgumentException("Select photos, videos, or both for export.");
                    ImmichService.ParseAlbumIds(config.AlbumIds);
                }
                if (scheduled)
                {
                    if (config.ExportScheduleOwner != owner || config.ExportRefreshInterval == "Disabled")
                        throw new InvalidOperationException("The Export schedule changed before it could start.");
                    Plugin.Instance.UpdateSchedule(config, ExportSchedule.Next(config, DateTimeOffset.UtcNow, TimeZoneInfo.Local),
                        "Scheduled Export accepted.");
                }
                return config.ApiKey;
            }
            async Task Run(string phase, Action<ExportProgress> progress, System.Threading.CancellationToken token)
            {
                if (phase == "Direct")
                {
                    await new DirectCatalog(library, users, fileSystem, configuration, serverHost, verification)
                        .RefreshAsync(config, owner, progress, token, Plugin.Instance.Checkpoints).ConfigureAwait(false);
                    Plugin.Instance.Runtime.RecordCatalog(config, true);
                    return;
                }
                using (var client = new ImmichClient(new Uri(config.ServerUrl), config.ApiKey, config.AllowInsecureHttp))
                {
                    var selected = ImmichService.ParseAlbumIds(config.AlbumIds);
                    var managed = new ManagedExport(client, config.OutputRoot, progress);
                    var approval = new ConversionApproval(scheduled,
                        cancellation => Plugin.Instance.Jobs.WaitForConversionApprovalAsync(cancellation));
                    async Task<ManagedExport.VideoImportDecision> ReviewVideo(Guid albumId, Guid assetId, string path,
                        System.Threading.CancellationToken cancellation)
                    {
                        progress(new ExportProgress { Stage = "Checking video for conversion", Asset = assetId.ToString("D"),
                            PendingConversions = approval.Skipped });
                        var requiresConversion = await normalizer.RequiresConversionAsync(path, cancellation).ConfigureAwait(false);
                        return await approval.DecideAsync(requiresConversion, cancellation).ConfigureAwait(false);
                    }
                    if (phase == "Export")
                    {
                        managed.EnsureInitialized();
                        var checkpoint = Plugin.Instance.Checkpoints.Begin(config, "Export", owner);
                        var albums = await client.GetAlbumsAsync(token).ConfigureAwait(false);
                        var fingerprints = new System.Collections.Generic.Dictionary<Guid, string>();
                        var counts = new ManagedResult();
                        var completed = 0;
                        foreach (var id in selected)
                        {
                            token.ThrowIfCancellationRequested();
                            var album = albums.SingleOrDefault(value => value.Id == id)
                                ?? throw new InvalidOperationException("A selected Export album is no longer available.");
                            var assets = await client.GetAlbumAssetsAsync(album, token).ConfigureAwait(false);
                            var fingerprint = RefreshCheckpoints.Inventory(album, assets);
                            fingerprints.Add(id, fingerprint);
                            var preview = await managed.PreviewAsync(new[] { id }, config.ExportPhotos, config.ExportVideos, token).ConfigureAwait(false);
                            var albumResult = await managed.ApplyAsync(new[] { id }, config.ExportPhotos, config.ExportVideos,
                                preview.Snapshot, false, Array.Empty<string>(), token, ReviewVideo).ConfigureAwait(false);
                            await new ExportLibraryService(library, configuration).CreateAndScanAsync(config.OutputRoot, fileSystem, user,
                                progress, token, config.NormalizeExportVideos).ConfigureAwait(false);
                            await VerifyInventoriesAsync(client, fingerprints, token).ConfigureAwait(false);
                            counts.Added += albumResult.Added; counts.Updated += albumResult.Updated; counts.Unchanged += albumResult.Unchanged;
                            counts.Conflicts += albumResult.Conflicts; counts.Removed += albumResult.Removed;
                            var current = await client.GetAlbumAssetsAsync(album, token).ConfigureAwait(false);
                            if (fingerprint != RefreshCheckpoints.Inventory(album, current))
                                throw new InvalidOperationException("An Export album changed during refresh; resume to recheck it.");
                            if (albumResult.Conflicts == 0 && albumResult.Skipped == 0)
                            {
                                Plugin.Instance.Checkpoints.CompleteAlbum("Export", checkpoint, id, fingerprint);
                                completed++;
                            }
                            progress(new ExportProgress { Stage = "Export album verified", Album = album.Name, Counts = counts,
                                CompletedAlbums = completed, PendingConversions = approval.Skipped });
                        }
                        await new ExportLibraryService(library, configuration).CreateAndScanAsync(config.OutputRoot, fileSystem, user,
                            progress, token, config.NormalizeExportVideos).ConfigureAwait(false);
                        await VerifyInventoriesAsync(client, fingerprints, token).ConfigureAwait(false);
                        var queued = (await managed.GetPendingVideoConversionsAsync(token).ConfigureAwait(false)).Count;
                        var thumbnails = config.ExportVideos ? await FillExportThumbnailsAsync(managed, client, config,
                            selected, user, token).ConfigureAwait(false) : null;
                        await VerifyInventoriesAsync(client, fingerprints, token).ConfigureAwait(false);
                        if (approval.CanVerifyCatalog(counts.Conflicts)) Plugin.Instance.Runtime.RecordCatalog(config, false);
                        progress(new ExportProgress { Stage = "Export libraries verified", Counts = counts, CompletedAlbums = completed,
                            PendingConversions = approval.Skipped, QueuedConversions = queued, MediaVerification = thumbnails });
                        return;
                    }
                    var reviewedInventories = await ReadInventoriesAsync(client, selected, token).ConfigureAwait(false);
                    var result = await managed.ApplyAsync(selected, config.ExportPhotos, config.ExportVideos,
                        snapshot, remove, paths, token, ReviewVideo).ConfigureAwait(false);
                    await new ExportLibraryService(library, configuration).CreateAndScanAsync(config.OutputRoot, fileSystem, user,
                        progress, token, config.NormalizeExportVideos).ConfigureAwait(false);
                    await VerifyInventoriesAsync(client, reviewedInventories, token).ConfigureAwait(false);
                    var pendingQueue = (await managed.GetPendingVideoConversionsAsync(token).ConfigureAwait(false)).Count;
                    var appliedThumbnails = config.ExportVideos ? await FillExportThumbnailsAsync(managed, client, config,
                        selected, user, token).ConfigureAwait(false) : null;
                    await VerifyInventoriesAsync(client, reviewedInventories, token).ConfigureAwait(false);
                    if (approval.CanVerifyCatalog(result.Conflicts)) Plugin.Instance.Runtime.RecordCatalog(config, false);
                    progress(new ExportProgress { Stage = "Export libraries verified", Counts = result,
                        PendingConversions = approval.Skipped, QueuedConversions = pendingQueue, MediaVerification = appliedThumbnails });
                }
            }
            return operation == "Both" ?
                Plugin.Instance.Jobs.StartBoth(Prepare, (progress, token) => Run("Export", progress, token),
                    (progress, token) => Run("Direct", progress, token)) :
                Plugin.Instance.Jobs.Start(operation, Prepare, (progress, token) => Run(operation, progress, token),
                    scheduled ? "Scheduled" : "Manual");
        }
        private Task<string> FillExportThumbnailsAsync(ManagedExport managed, ImmichClient client, ImmichConfiguration config,
            System.Collections.Generic.IReadOnlyCollection<Guid> selected, MediaBrowser.Controller.Entities.User owner,
            System.Threading.CancellationToken token) =>
            videoThumbnails.FillExportAsync(managed, client, config.OutputRoot, selected, config.NormalizeExportVideos,
                owner, () =>
                {
                    var currentOwner = users.GetUserById(owner.InternalId);
                    var policy = currentOwner == null ? null : users.GetUserPolicy(currentOwner);
                    if (policy == null || !policy.IsAdministrator || policy.IsDisabled)
                        throw new UnauthorizedAccessException("An active administrator is required for Export thumbnail refresh.");
                    if (!RuntimeStateStore.SameBinding(config, Plugin.Instance.ReadSettings()))
                        throw new UnauthorizedAccessException("Export settings changed during video thumbnail refresh.");
                }, token);

        private static async Task<System.Collections.Generic.Dictionary<Guid, string>> ReadInventoriesAsync(
            ImmichClient client, System.Collections.Generic.IReadOnlyCollection<Guid> selected,
            System.Threading.CancellationToken token)
        {
            var albums = await client.GetAlbumsAsync(token).ConfigureAwait(false);
            var result = new System.Collections.Generic.Dictionary<Guid, string>();
            foreach (var id in selected)
            {
                var album = albums.SingleOrDefault(value => value.Id == id)
                    ?? throw new InvalidOperationException("A selected Export album is no longer available.");
                var assets = await client.GetAlbumAssetsAsync(album, token).ConfigureAwait(false);
                result.Add(id, RefreshCheckpoints.Inventory(album, assets));
            }
            return result;
        }

        private static async Task VerifyInventoriesAsync(ImmichClient client,
            System.Collections.Generic.Dictionary<Guid, string> expected, System.Threading.CancellationToken token)
        {
            var current = await ReadInventoriesAsync(client, expected.Keys.ToArray(), token).ConfigureAwait(false);
            if (expected.Any(pair => !current.TryGetValue(pair.Key, out var value) || value != pair.Value))
                throw new InvalidOperationException("An Export album changed during refresh; resume to recheck it before conversion.");
        }

        private void RequireRequest()
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
        }
    }
}
