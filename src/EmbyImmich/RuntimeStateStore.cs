using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EmbyImmich
{
    public sealed class SetupStatus
    {
        public bool ConnectionVerified { get; set; }
        public bool PermissionsVerified { get; set; }
        public bool RequiresExport { get; set; }
        public bool RequiresDirect { get; set; }
        public bool ExportLibraryReady { get; set; }
        public bool DirectCatalogReady { get; set; }
        public bool Complete { get; set; }
        public string DirectLibraryId { get; set; }
        public string ExportLibraryId { get; set; }
        public string[] LegacyLibraryNames { get; set; } = Array.Empty<string>();
        public bool LibrariesResetPending { get; set; }
        public bool ExportRefreshCancelled { get; set; }
        public string Message { get; set; }
    }

    internal sealed class RuntimeState
    {
        public string Binding { get; set; }
        public string ConnectionBinding { get; set; }
        public string PermissionsBinding { get; set; }
        public string ExportBinding { get; set; }
        public string DirectBinding { get; set; }
        public bool ConnectionVerified { get; set; }
        public bool PermissionsVerified { get; set; }
        public bool ExportCatalogVerified { get; set; }
        public bool DirectCatalogVerified { get; set; }
        public int DirectMediaVerificationVersion { get; set; }
        public bool LibrariesResetPending { get; set; }
        public bool ExportRefreshCancelled { get; set; }
        public RefreshStatus ExportStatus { get; set; }
        public RefreshStatus DirectStatus { get; set; }
        public RefreshStatus ConversionStatus { get; set; }
        public bool ConversionPaused { get; set; }
    }

    internal sealed class RuntimeStateStore
    {
        private readonly object sync = new object();
        private readonly string path;

        internal RuntimeStateStore(string path)
        {
            this.path = path ?? throw new ArgumentNullException(nameof(path));
            lock (sync)
            {
                var state = ReadFile();
                if (Interrupt(state.ExportStatus) | Interrupt(state.DirectStatus) | Interrupt(state.ConversionStatus)) Write(state);
            }
        }

        private static bool Interrupt(RefreshStatus status)
        {
            if (status == null || status.State != "Running" && status.State != "Cancelling" && status.State != "AwaitingApproval") return false;
            status.State = "Interrupted";
            status.ConversionReviewId = null;
            status.Error = "Emby restarted during this refresh. Completed files were retained; review and retry.";
            status.FinishedAt = DateTimeOffset.UtcNow;
            return true;
        }

        internal SetupStatus ReadSetup(ImmichConfiguration settings, bool exportExists, bool directExists)
        {
            lock (sync)
            {
                var state = ReadBound(settings);
                var result = new SetupStatus
                {
                    ConnectionVerified = state.ConnectionVerified,
                    PermissionsVerified = state.PermissionsVerified,
                    LibrariesResetPending = state.LibrariesResetPending,
                    ExportRefreshCancelled = state.ExportRefreshCancelled,
                    RequiresExport = !string.IsNullOrWhiteSpace(settings.AlbumIds),
                    RequiresDirect = !string.IsNullOrWhiteSpace(settings.DirectAlbumIds),
                    ExportLibraryReady = (state.ExportCatalogVerified || AcceptedManualSkip(state.ExportStatus)) &&
                        CleanExport(state.ExportStatus) && exportExists,
                    DirectCatalogReady = state.DirectCatalogVerified && state.DirectMediaVerificationVersion == 1 &&
                        Clean(state.DirectStatus) && !string.IsNullOrWhiteSpace(state.DirectStatus.MediaVerification) && directExists
                };
                result.Complete = result.ConnectionVerified && result.PermissionsVerified &&
                    (result.RequiresExport || result.RequiresDirect) &&
                    (!result.RequiresExport || result.ExportLibraryReady) &&
                    (!result.RequiresDirect || result.DirectCatalogReady);
                result.Message = result.Complete ? "Server setup verified. Client viewing and playback require separate testing." :
                    !result.ConnectionVerified ? "Save settings and test the Immich connection." :
                    !result.RequiresExport && !result.RequiresDirect ? "Select albums and delivery modes, then save." :
                    !result.PermissionsVerified ? "Check selected album read and download permissions." :
                    result.RequiresExport && !result.ExportLibraryReady ? "Refresh Export Channel to create or verify its library and index." :
                    "Refresh Direct Channel to verify its catalog, photo previews, video probes, and sampled original media.";
                return result;
            }
        }

        internal RefreshStatus ReadRefresh(ImmichConfiguration settings)
        {
            lock (sync)
            {
                var state = ReadBound(settings);
                var latest = state.ExportStatus == null ? state.DirectStatus :
                    state.DirectStatus == null ? state.ExportStatus :
                    state.ExportStatus.StartedAt >= state.DirectStatus.StartedAt ? state.ExportStatus : state.DirectStatus;
                var result = latest?.Copy(false) ?? new RefreshStatus();
                result.ExportStatus = state.ExportStatus?.Copy(false);
                result.DirectStatus = state.DirectStatus?.Copy(false);
                result.ConversionStatus = state.ConversionStatus?.Copy(false);
                result.ConversionPaused = state.ConversionPaused;
                return result;
            }
        }

        internal void RecordConnection(ImmichConfiguration settings, bool verified = true) =>
            Update(settings, state =>
            {
                state.ConnectionVerified = verified;
                if (verified)
                {
                    foreach (var status in new[] { state.ExportStatus, state.DirectStatus })
                        if (status?.SetupField == "ServerUrl" || status?.SetupField == "ApiKey") status.SetupField = null;
                }
            });
        internal void RecordPermissions(ImmichConfiguration settings, bool verified = true) =>
            Update(settings, state => state.PermissionsVerified = verified);
        internal void RecordCatalog(ImmichConfiguration settings, bool direct) => Update(settings, state =>
        {
            if (direct) { state.DirectCatalogVerified = true; state.DirectMediaVerificationVersion = 1; }
            else state.ExportCatalogVerified = true;
        });

        internal void RecordRefresh(ImmichConfiguration settings, RefreshStatus status) => Update(settings, state =>
        {
            if (status.Operation == "Direct") state.DirectStatus = status.Copy(false);
            else state.ExportStatus = status.Copy(false);
            if (status.Operation != "Direct" && (status.State == "Cancelling" || status.State == "Cancelled")) state.ExportRefreshCancelled = true;
            if (status.Operation != "Direct" && status.State == "Running" && status.Origin != "Scheduled") state.ExportRefreshCancelled = false;
            if (status.State == "Running" || status.State == "AwaitingApproval" || status.State == "Cancelling" || status.State == "Cancelled" || status.State == "Failed" || status.State == "Interrupted")
            {
                if (status.Operation == "Direct") state.DirectCatalogVerified = false;
                else state.ExportCatalogVerified = false;
            }
            if (status.State == "Failed" && (status.SetupField == "ServerUrl" || status.SetupField == "ApiKey"))
            {
                state.ConnectionVerified = false;
                state.PermissionsVerified = false;
            }
            if (state.LibrariesResetPending && (Clean(status) || AcceptedManualSkip(status)) && status.Origin != "Scheduled" &&
                (!string.IsNullOrWhiteSpace(settings.AlbumIds) || !string.IsNullOrWhiteSpace(settings.DirectAlbumIds)) &&
                (string.IsNullOrWhiteSpace(settings.AlbumIds) || (state.ExportCatalogVerified || AcceptedManualSkip(state.ExportStatus)) &&
                    CleanExport(state.ExportStatus) && state.ExportStatus.Origin != "Scheduled") &&
                (string.IsNullOrWhiteSpace(settings.DirectAlbumIds) || state.DirectCatalogVerified && state.DirectMediaVerificationVersion == 1 &&
                    Clean(state.DirectStatus) && state.DirectStatus.Origin != "Scheduled" &&
                    !string.IsNullOrWhiteSpace(state.DirectStatus.MediaVerification)))
                state.LibrariesResetPending = false;
        });

        internal void RecordConversion(ImmichConfiguration settings, RefreshStatus status) => Update(settings, state =>
        {
            state.ConversionStatus = status.Copy(false);
            if (status.State == "Cancelling" || status.State == "Cancelled") state.ConversionPaused = true;
            if (status.State == "Running" && status.Origin == "Manual") state.ConversionPaused = false;
        });

        internal bool IsConversionPaused(ImmichConfiguration settings)
        {
            lock (sync) return ReadBound(settings).ConversionPaused;
        }

        internal void ResetLibraries(ImmichConfiguration settings) => Update(settings, state =>
        {
            state.ExportCatalogVerified = false;
            state.DirectCatalogVerified = false;
            state.DirectMediaVerificationVersion = 0;
            state.ExportStatus = null;
            state.DirectStatus = null;
            state.ConversionStatus = null;
            state.LibrariesResetPending = true;
        });

        internal bool AreLibrariesReset(ImmichConfiguration settings)
        {
            lock (sync) return ReadBound(settings).LibrariesResetPending;
        }

        internal bool IsSchedulePaused(ImmichConfiguration settings)
        {
            lock (sync)
            {
                var state = ReadBound(settings);
                return state.LibrariesResetPending || state.ExportRefreshCancelled;
            }
        }

        internal void Reset() { lock (sync) Plugin.DeleteSettingsFile(path); }
        internal static bool SameBinding(ImmichConfiguration first, ImmichConfiguration second) =>
            Binding(first) == Binding(second);

        private void Update(ImmichConfiguration settings, Action<RuntimeState> update)
        {
            lock (sync)
            {
                var state = ReadBound(settings);
                update(state);
                Write(state);
            }
        }

        private RuntimeState ReadBound(ImmichConfiguration settings)
        {
            var state = ReadFile();
            var binding = Binding(settings);
            var connection = Hash(new { settings.ServerUrl, settings.ApiKey, settings.AllowInsecureHttp });
            var permissions = Hash(new { connection, settings.AlbumIds, settings.DirectAlbumIds, settings.ExportPhotos, settings.ExportVideos });
            var export = Hash(new { connection, settings.AlbumIds, settings.ExportPhotos, settings.ExportVideos,
                settings.NormalizeExportVideos, settings.OutputRoot });
            var direct = Hash(new { connection, settings.DirectAlbumIds, settings.EmbyPublicUrl });
            if (state.ConnectionBinding == null && state.Binding != binding) state = new RuntimeState();
            if (state.ConnectionBinding != null)
            {
                if (state.ConnectionBinding != connection) state.ConnectionVerified = false;
                if (state.PermissionsBinding != permissions) state.PermissionsVerified = false;
                if (state.ExportBinding != export) { state.ExportCatalogVerified = false; state.ExportStatus = null; state.ConversionStatus = null; }
                if (state.DirectBinding != direct) { state.DirectCatalogVerified = false; state.DirectStatus = null; }
            }
            state.Binding = binding;
            state.ConnectionBinding = connection;
            state.PermissionsBinding = permissions;
            state.ExportBinding = export;
            state.DirectBinding = direct;
            return state;
        }

        private RuntimeState ReadFile()
        {
            try
            {
                return JsonSerializer.Deserialize<RuntimeState>(File.ReadAllText(path, Encoding.UTF8)) ??
                    throw new InvalidDataException("The Immich setup/status file is invalid.");
            }
            catch (FileNotFoundException) { return new RuntimeState(); }
            catch (DirectoryNotFoundException) { return new RuntimeState(); }
        }

        private void Write(RuntimeState state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(state), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static string Binding(ImmichConfiguration settings) => Hash(new
        {
            settings.ServerUrl, settings.ApiKey, settings.AllowInsecureHttp, settings.OutputRoot,
            settings.AlbumIds, settings.DirectAlbumIds, settings.ExportPhotos, settings.ExportVideos,
            settings.NormalizeExportVideos, settings.EmbyPublicUrl
        });
        private static string Hash(object value)
        {
            using (var hash = SHA256.Create())
            {
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
            }
        }
        private static bool Clean(RefreshStatus status) => status?.State == "Completed" &&
            string.IsNullOrEmpty(status.Error) && status.Conflicts == 0;

        private static bool CleanExport(RefreshStatus status) => Clean(status) || AcceptedManualSkip(status);

        // A terminal partial status from the previous release was written only after Export verification finished.
        private static bool AcceptedManualSkip(RefreshStatus status) =>
            status != null && status.Operation == "Export" && status.Origin == "Manual" &&
            status.State == "Partial" && status.SkippedConversionsByAdmin && status.PendingConversions > 0 &&
            status.Stage == "Videos skipped at administrator request" &&
            string.IsNullOrEmpty(status.Error) && status.Conflicts == 0;
    }
}
