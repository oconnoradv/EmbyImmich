using System;
using System.IO;
using Xunit;
using System.Text.Json;

namespace EmbyImmich.Tests
{
    public sealed class RuntimeStateTests
    {
        [Fact]
        public void CancellingExportSurvivesRestartAndSettingsChangesUntilManualResume()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-cancel-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var config = Settings();
                var store = new RuntimeStateStore(path);
                store.RecordRefresh(config, new RefreshStatus { Operation = "Export", State = "Cancelling", Origin = "Manual" });
                var restarted = new RuntimeStateStore(path);
                Assert.True(restarted.IsSchedulePaused(config));
                Assert.Equal("Interrupted", restarted.ReadRefresh(config).State);
                config.NormalizeExportVideos = false;
                Assert.True(restarted.IsSchedulePaused(config));
                restarted.RecordRefresh(config, new RefreshStatus { Operation = "Direct", State = "Running", Origin = "Manual" });
                Assert.True(restarted.IsSchedulePaused(config));
                restarted.RecordRefresh(config, new RefreshStatus { Operation = "Export", State = "Running", Origin = "Manual" });
                Assert.False(restarted.IsSchedulePaused(config));
                Assert.False(restarted.ReadSetup(config, true, true).ExportLibraryReady);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void VerifiedSetupRequiresCleanCatalogsAndLiveLibrariesAndSurvivesRestart()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-runtime-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var store = new RuntimeStateStore(path);
                var config = Settings();
                store.RecordConnection(config);
                store.RecordPermissions(config);
                store.RecordCatalog(config, false);
                store.RecordCatalog(config, true);
                Assert.False(store.ReadSetup(config, true, true).Complete);
                store.RecordRefresh(config, Completed("Export"));
                store.RecordRefresh(config, Completed("Direct"));
                Assert.True(store.ReadSetup(config, true, true).Complete);
                Assert.False(store.ReadSetup(config, false, true).Complete);
                var restarted = new RuntimeStateStore(path);
                Assert.True(restarted.ReadSetup(config, true, true).Complete);
                Assert.Equal("Completed", restarted.ReadRefresh(config).ExportStatus.State);
                Assert.Equal("Completed", restarted.ReadRefresh(config).DirectStatus.State);
                Assert.DoesNotContain(config.ApiKey, File.ReadAllText(path));
                config.ShowSetupTools = true;
                Assert.True(restarted.ReadSetup(config, true, true).Complete);
                config.ApiKey = "changed-key";
                Assert.False(restarted.ReadSetup(config, true, true).ConnectionVerified);
                Assert.Equal("Idle", restarted.ReadRefresh(config).State);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void LegacyIndexOnlyCompletionDoesNotCertifyDirectMedia()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-legacy-proof-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var store = new RuntimeStateStore(path);
                var config = Settings();
                store.RecordConnection(config);
                store.RecordPermissions(config);
                store.RecordCatalog(config, false);
                store.RecordCatalog(config, true);
                store.RecordRefresh(config, Completed("Export"));
                store.RecordRefresh(config, Completed("Direct"));
                var old = JsonSerializer.Deserialize<RuntimeState>(File.ReadAllText(path));
                old.DirectMediaVerificationVersion = 0;
                old.DirectStatus.MediaVerification = null;
                File.WriteAllText(path, JsonSerializer.Serialize(old));
                var status = store.ReadSetup(config, true, true);
                Assert.True(status.ExportLibraryReady);
                Assert.False(status.DirectCatalogReady);
                Assert.False(status.Complete);
                store.RecordCatalog(config, true);
                Assert.False(store.ReadSetup(config, true, true).Complete);
                store.RecordRefresh(config, Completed("Direct"));
                Assert.True(store.ReadSetup(config, true, true).Complete);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void RunningRefreshRecoversAsInterruptedWithoutErasingTheOtherMode()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-runtime-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var config = Settings();
                var store = new RuntimeStateStore(path);
                store.RecordRefresh(config, Completed("Export"));
                store.RecordRefresh(config, new RefreshStatus
                {
                    Id = "direct-job", Operation = "Direct", State = "Running",
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(1)
                });
                store.RecordCatalog(config, true);
                var restarted = new RuntimeStateStore(path);
                var dashboard = restarted.ReadRefresh(config);
                Assert.Equal("Interrupted", dashboard.DirectStatus.State);
                Assert.Equal("Completed", dashboard.ExportStatus.State);
                Assert.False(restarted.ReadSetup(config, true, true).DirectCatalogReady);
                dashboard.ExportStatus.State = "mutated";
                Assert.Equal("Completed", restarted.ReadRefresh(config).ExportStatus.State);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void RestartInvalidatesAnUnansweredConversionReview()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-review-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var config = Settings();
                var store = new RuntimeStateStore(path);
                store.RecordRefresh(config, new RefreshStatus
                {
                    Id = "export-job", Operation = "Export", State = "AwaitingApproval",
                    ConversionReviewId = "review-id", StartedAt = DateTimeOffset.UtcNow
                });
                var status = new RuntimeStateStore(path).ReadRefresh(config);
                Assert.Equal("Interrupted", status.State);
                Assert.Null(status.ConversionReviewId);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void CancelledConversionStaysPausedUntilManualResumeWithoutReplacingExportStatus()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-conversion-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var config = Settings();
                var store = new RuntimeStateStore(path);
                store.RecordRefresh(config, Completed("Export"));
                store.RecordConversion(config, new RefreshStatus { Operation = "Conversion", State = "Cancelling" });
                var restarted = new RuntimeStateStore(path);
                var status = restarted.ReadRefresh(config);
                Assert.True(status.ConversionPaused);
                Assert.Equal("Interrupted", status.ConversionStatus.State);
                Assert.Equal("Completed", status.ExportStatus.State);
                restarted.RecordConversion(config, new RefreshStatus { Operation = "Conversion", State = "Running", Origin = "Manual" });
                Assert.False(restarted.IsConversionPaused(config));
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void WarningOrFailedRefreshNeverMarksSetupCompleteAndResetClearsProofOnly()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-runtime-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var config = Settings();
                config.DirectAlbumIds = "";
                var store = new RuntimeStateStore(path);
                store.RecordConnection(config);
                store.RecordPermissions(config);
                store.RecordCatalog(config, false);
                var result = Completed("Export");
                result.Conflicts = 1;
                store.RecordRefresh(config, result);
                Assert.False(store.ReadSetup(config, true, false).Complete);
                result.Conflicts = 0;
                store.RecordRefresh(config, result);
                Assert.True(store.ReadSetup(config, true, false).Complete);
                var media = Path.Combine(directory, "existing.jpg");
                File.WriteAllText(media, "preserve");
                store.Reset();
                Assert.False(store.ReadSetup(config, true, false).Complete);
                Assert.Equal("preserve", File.ReadAllText(media));
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void AdministratorSkippedConversionIsReadyOnlyAfterVerifiedExport()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-runtime-skip-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var config = Settings();
                config.DirectAlbumIds = "";
                var store = new RuntimeStateStore(path);
                store.RecordConnection(config);
                store.RecordPermissions(config);
                var partial = new RefreshStatus
                {
                    Operation = "Export", Origin = "Manual", State = "Partial", PendingConversions = 1,
                    SkippedConversionsByAdmin = true, Stage = "Videos skipped at administrator request"
                };
                store.RecordRefresh(config, partial);
                Assert.True(store.ReadSetup(config, true, false).Complete);
                Assert.False(store.ReadSetup(config, false, false).Complete);
                Assert.True(new RuntimeStateStore(path).ReadSetup(config, true, false).Complete);

                partial.Conflicts = 1;
                store.RecordRefresh(config, partial);
                Assert.False(store.ReadSetup(config, true, false).Complete);
                partial.Conflicts = 0;
                partial.Origin = "Scheduled";
                store.RecordRefresh(config, partial);
                Assert.False(store.ReadSetup(config, true, false).Complete);
                partial.Origin = "Manual";
                partial.Stage = "Import incomplete; videos needing conversion remain for review";
                store.RecordRefresh(config, partial);
                Assert.False(store.ReadSetup(config, true, false).Complete);
                partial.Stage = "Videos skipped at administrator request";
                partial.State = "Failed";
                store.RecordRefresh(config, partial);
                Assert.False(store.ReadSetup(config, true, false).Complete);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void AdministratorSkippedConversionCanCompleteManualResetRecovery()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-runtime-skip-reset-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "state.json");
            try
            {
                var config = Settings();
                config.DirectAlbumIds = "";
                var store = new RuntimeStateStore(path);
                store.ResetLibraries(config);
                store.RecordRefresh(config, new RefreshStatus { Operation = "Export", State = "Running", Origin = "Manual" });
                store.RecordCatalog(config, false);
                store.RecordRefresh(config, new RefreshStatus
                {
                    Operation = "Export", Origin = "Manual", State = "Partial", PendingConversions = 1,
                    SkippedConversionsByAdmin = true, Stage = "Videos skipped at administrator request"
                });
                Assert.False(store.IsSchedulePaused(config));
                Assert.True(store.ReadSetup(config, true, false).ExportLibraryReady);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }
        private static ImmichConfiguration Settings() => new ImmichConfiguration
        {
            ServerUrl = "https://immich.example", ApiKey = "private-source-key",
            AlbumIds = "a1111111-1111-4111-8111-111111111111",
            DirectAlbumIds = "b1111111-1111-4111-8111-111111111111"
        };

        [Fact]
        public void LibraryResetPreservesSettingsAndConnectionProofsAndPausesUntilBothModesAreRebuilt()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-library-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var config = Settings();
                config.ExportRefreshInterval = "12";
                config.OutputRoot = Path.Combine(directory, "exports");
                config.ExportScheduleOwner = 42;
                config.ExportScheduleNextAt = DateTimeOffset.UtcNow.AddHours(1);
                var settingsPath = Path.Combine(directory, "settings.json");
                var settings = new SettingsStore(settingsPath);
                settings.Save(config);
                var before = File.ReadAllBytes(settingsPath);
                var path = Path.Combine(directory, "runtime.json");
                var runtime = new RuntimeStateStore(path);
                runtime.RecordConnection(config); runtime.RecordPermissions(config);
                runtime.RecordCatalog(config, false); runtime.RecordCatalog(config, true);
                runtime.RecordRefresh(config, Completed("Export")); runtime.RecordRefresh(config, Completed("Direct"));
                runtime.ResetLibraries(config);
                Assert.Equal(before, File.ReadAllBytes(settingsPath));
                var setup = runtime.ReadSetup(config, false, false);
                Assert.True(setup.ConnectionVerified);
                Assert.True(setup.PermissionsVerified);
                Assert.True(setup.LibrariesResetPending);
                Assert.False(setup.Complete);
                Assert.Null(runtime.ReadRefresh(config).ExportStatus);
                Assert.Null(runtime.ReadRefresh(config).DirectStatus);
                runtime = new RuntimeStateStore(path);
                Assert.True(runtime.AreLibrariesReset(config));
                runtime.RecordCatalog(config, false);
                runtime.RecordRefresh(config, Completed("Export"));
                Assert.True(runtime.AreLibrariesReset(config));
                runtime.RecordRefresh(config, new RefreshStatus { Operation = "Direct", State = "Failed", Error = "Media verification failed" });
                Assert.True(runtime.AreLibrariesReset(config));
                runtime.RecordCatalog(config, true);
                runtime.RecordRefresh(config, Completed("Direct"));
                Assert.False(runtime.AreLibrariesReset(config));
                Assert.True(runtime.ReadSetup(config, true, true).Complete);
                Assert.Equal(before, File.ReadAllBytes(settingsPath));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void SettingsChangesInvalidateOnlyDependentProofsAndModeHistory()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-binding-" + Guid.NewGuid().ToString("N"));
            try
            {
                var config = Settings();
                var store = new RuntimeStateStore(Path.Combine(directory, "state.json"));
                store.RecordConnection(config); store.RecordPermissions(config);
                store.RecordCatalog(config, false); store.RecordCatalog(config, true);
                store.RecordRefresh(config, Completed("Export")); store.RecordRefresh(config, Completed("Direct"));
                config.ExportRefreshInterval = "12";
                Assert.True(store.ReadSetup(config, true, true).Complete);
                config.OutputRoot = "different";
                var status = store.ReadSetup(config, true, true);
                Assert.True(status.ConnectionVerified);
                Assert.True(status.PermissionsVerified);
                Assert.True(status.DirectCatalogReady);
                Assert.False(status.ExportLibraryReady);
                Assert.Equal("Completed", store.ReadRefresh(config).DirectStatus.State);
                config.DirectAlbumIds = "c1111111-1111-4111-8111-111111111111";
                Assert.True(store.ReadSetup(config, true, true).ConnectionVerified);
                Assert.False(store.ReadSetup(config, true, true).PermissionsVerified);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }
        [Fact]
        public void RevalidatedConnectionClearsParameterHighlightButPreservesTheFailedRefresh()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-revalidation-" + Guid.NewGuid().ToString("N"));
            try
            {
                var config = Settings();
                var store = new RuntimeStateStore(Path.Combine(directory, "state.json"));
                store.RecordConnection(config); store.RecordPermissions(config);
                store.RecordRefresh(config, new RefreshStatus
                {
                    Operation = "Direct", State = "Failed", Error = "Authentication failed.", SetupField = "ApiKey"
                });
                Assert.False(store.ReadSetup(config, true, true).ConnectionVerified);
                store.RecordConnection(config);
                var status = new RuntimeStateStore(Path.Combine(directory, "state.json")).ReadRefresh(config).DirectStatus;
                Assert.Null(status.SetupField);
                Assert.Equal("Failed", status.State);
                Assert.Equal("Authentication failed.", status.Error);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }
        private static RefreshStatus Completed(string operation) => new RefreshStatus
        {
            Id = Guid.NewGuid().ToString("N"), Operation = operation, State = "Completed",
            StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow,
            MediaVerification = operation == "Direct" ? "Verified Direct media scope." : null
        };
    }
}
