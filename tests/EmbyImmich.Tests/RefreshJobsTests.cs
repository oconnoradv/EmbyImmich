using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class RefreshJobsTests
    {
        [Fact]
        public async Task BothSequencesChannelsUnderOneGateWithIndependentProgressAndPersistedOutcomes()
        {
            var exporting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var direct = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var saved = new List<RefreshStatus>();
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure"), saved.Add,
                new RefreshStatus { DirectStatus = new RefreshStatus { Id = "old-direct", State = "Completed" } }))
            {
                var accepted = jobs.StartBoth(() => "", async (progress, token) =>
                {
                    progress(new ExportProgress
                    {
                        Stage = "Export libraries verified",
                        Total = 2,
                        Counts = new ManagedResult { Added = 2 },
                        CompletedAlbums = 1,
                        QueuedConversions = 2,
                        MediaVerification = "Export thumbnails"
                    });
                    exporting.SetResult(true);
                    await exported.Task;
                }, async (progress, token) =>
                {
                    direct.SetResult(true);
                    await finished.Task;
                    progress(new ExportProgress
                    {
                        Total = 1,
                        Counts = new ManagedResult { Unchanged = 1 },
                        MediaVerification = "Direct media"
                    });
                });
                await exporting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(jobs.Read().IsCombined);
                Assert.Equal("Direct", jobs.Read().PendingOperation);
                Assert.Equal("old-direct", jobs.Read().DirectStatus.Id);
                exported.SetResult(true);
                await direct.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var phase = jobs.Read();
                Assert.Equal(accepted.Id, phase.Id);
                Assert.Equal("Direct", phase.Operation);
                Assert.Null(phase.PendingOperation);
                Assert.Equal(0, phase.Total);
                Assert.Equal(0, phase.CompletedAlbums);
                Assert.Equal(0, phase.QueuedConversions);
                Assert.Null(phase.MediaVerification);
                Assert.Equal("Completed", phase.ExportStatus.State);
                Assert.Equal(2, phase.ExportStatus.Added);
                Assert.Equal(2, phase.ExportStatus.QueuedConversions);
                Assert.Equal("Export thumbnails", phase.ExportStatus.MediaVerification);
                Assert.Equal(0, gate.CurrentCount);
                Assert.Throws<InvalidOperationException>(() => jobs.Start("Export", () => "", (_, __) => Task.CompletedTask));
                Assert.Throws<InvalidOperationException>(() => jobs.StartBoth(() => "",
                    (_, __) => Task.CompletedTask, (_, __) => Task.CompletedTask));
                finished.SetResult(true);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Completed", jobs.Read().DirectStatus.State);
                Assert.Equal(accepted.Id, jobs.Read().DirectStatus.Id);
                Assert.Equal(accepted.Id, jobs.Read().ExportStatus.Id);
                Assert.Equal("Direct media", jobs.Read().DirectStatus.MediaVerification);
                Assert.Equal(1, gate.CurrentCount);
                Assert.Collection(saved, state => Assert.Equal("Running", state.State),
                    state => Assert.Equal("Completed", state.State), state => Assert.Equal("Direct", state.Operation),
                    state => Assert.Equal("Completed", state.State));
            }
        }

        [Theory]
        [InlineData("Export")]
        [InlineData("Direct")]
        public async Task BothRetainsEachFailureAndTheActualFailedStage(string failed)
        {
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => { }))
            {
                var directStarted = false;
                jobs.StartBoth(() => "private-key", (progress, _) =>
                {
                    progress(new ExportProgress { Stage = "Checking/downloading original" });
                    return failed == "Export" ? Task.FromException(new IOException("private-key https://private.example")) :
                        Task.CompletedTask;
                }, (progress, _) =>
                {
                    directStarted = true;
                    progress(new ExportProgress { Stage = "Verifying Direct media" });
                    return failed == "Direct" ? Task.FromException(new InvalidOperationException("private-key")) :
                        Task.CompletedTask;
                });
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                var status = jobs.Read();
                Assert.True(directStarted);
                Assert.Equal(failed == "Export" ? "Failed" : "Completed", status.ExportStatus.State);
                Assert.Equal(failed == "Direct" ? "Failed" : "Completed", status.DirectStatus.State);
                var failure = failed == "Export" ? status.ExportStatus : status.DirectStatus;
                Assert.Equal(failed == "Export" ? "Checking/downloading original" : "Verifying Direct media", failure.Stage);
                Assert.DoesNotContain("private-key", failure.Error);
                Assert.DoesNotContain("private.example", failure.Error);
                Assert.Equal(1, gate.CurrentCount);
            }
        }

        [Theory]
        [InlineData("Export")]
        [InlineData("Direct")]
        public async Task BothCancellationStopsRemainingWorkAndPreservesCompletedChannels(string phase)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure")))
            {
                var directStarted = false;
                var accepted = jobs.StartBoth(() => "", async (progress, token) =>
                {
                    progress(new ExportProgress { CompletedAlbums = 2 });
                    if (phase == "Export") { entered.SetResult(true); await Task.Delay(Timeout.Infinite, token); }
                }, async (progress, token) =>
                {
                    directStarted = true;
                    entered.SetResult(true);
                    await Task.Delay(Timeout.Infinite, token);
                });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                jobs.Cancel(accepted.Id);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                var status = jobs.Read();
                Assert.Equal("Cancelled", status.State);
                Assert.Equal(phase, status.Operation);
                Assert.Equal(phase == "Direct", directStarted);
                Assert.Equal(phase == "Export" ? "Direct" : null, status.PendingOperation);
                Assert.Equal(phase == "Export" ? "Cancelled" : "Completed", status.ExportStatus.State);
                Assert.Equal(2, status.ExportStatus.CompletedAlbums);
                Assert.Equal(1, gate.CurrentCount);
            }
        }

        [Theory]
        [InlineData("administrator")]
        [InlineData("401")]
        [InlineData("403")]
        public async Task BothDoesNotRunDirectAfterExportAuthorizationFailure(string failure)
        {
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => { }))
            {
                var directStarted = false;
                Exception error = failure == "administrator" ? new UnauthorizedAccessException("Administrator revoked") :
                    new System.Net.Http.HttpRequestException("Immich failed: HTTP " + failure);
                jobs.StartBoth(() => "", (_, __) => Task.FromException(error),
                    (_, __) => { directStarted = true; return Task.CompletedTask; });
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(directStarted);
                Assert.Equal("Failed", jobs.Read().ExportStatus.State);
                Assert.Equal("Direct", jobs.Read().PendingOperation);
                Assert.Equal(1, gate.CurrentCount);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task BothStopsAtPersistenceFailureWithoutReportingUnpersistedSuccess(bool directStart)
        {
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => { }, state =>
            {
                if (directStart ? state.Operation == "Direct" && state.State == "Running" :
                    state.Operation == "Export" && state.State == "Completed")
                    throw new IOException("Cannot save phase");
            }))
            {
                var directStarted = false;
                jobs.StartBoth(() => "", (_, __) => Task.CompletedTask,
                    (_, __) => { directStarted = true; return Task.CompletedTask; });
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(directStarted);
                Assert.Equal("Failed", jobs.Read().State);
                Assert.Equal(directStart ? "Completed" : "Failed", jobs.Read().ExportStatus.State);
                Assert.Equal(1, gate.CurrentCount);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task BothUsesTheExistingConversionReviewWithoutLeakingPartialExportProgress(bool approved)
        {
            var review = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure"),
                state => { if (state.State == "AwaitingApproval") review.TrySetResult(true); }))
            {
                var accepted = jobs.StartBoth(() => "", async (progress, token) =>
                {
                    if (!await jobs.WaitForConversionApprovalAsync(token))
                        progress(new ExportProgress { PendingConversions = 2 });
                }, (_, __) => Task.CompletedTask);
                await review.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Direct", jobs.Read().PendingOperation);
                Assert.Equal(accepted.Id, jobs.Read().Id);
                jobs.DecideConversions(jobs.Read().ConversionReviewId, approved);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(approved ? "Completed" : "Partial", jobs.Read().ExportStatus.State);
                Assert.Equal(approved ? 0 : 2, jobs.Read().ExportStatus.PendingConversions);
                Assert.Equal(!approved, jobs.Read().ExportStatus.SkippedConversionsByAdmin);
                Assert.False(jobs.Read().DirectStatus.SkippedConversionsByAdmin);
                Assert.Equal("Completed", jobs.Read().DirectStatus.State);
                Assert.Equal(0, jobs.Read().DirectStatus.PendingConversions);
                Assert.Null(jobs.Read().ConversionReviewId);
            }
        }

        [Fact]
        public void ConversionCannotStartAfterItsVerifiedExportChanges()
        {
            var verified = new RefreshStatus { Id = "verified", State = "Completed" };
            RefreshJobService.RequireUnchangedConversionSource(verified, new RefreshStatus { Id = "verified", State = "Completed" });
            Assert.Throws<InvalidOperationException>(() => RefreshJobService.RequireUnchangedConversionSource(
                verified, new RefreshStatus { Id = "new", State = "Failed" }));
            Assert.Throws<InvalidOperationException>(() => RefreshJobService.RequireUnchangedConversionSource(
                verified, new RefreshStatus { Id = "verified", State = "Interrupted" }));
            Assert.Throws<InvalidOperationException>(() => RefreshJobService.RequireUnchangedConversionSource(
                verified, new RefreshStatus { Id = "verified", State = "Partial", Conflicts = 1 }));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ConversionDecisionAppliesToThePendingReview(bool approved)
        {
            var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure"),
                state => { if (state.State == "AwaitingApproval") waiting.TrySetResult(true); }))
            {
                bool? decision = null;
                jobs.Start("Export", () => "", async (progress, token) =>
                {
                    decision = await jobs.WaitForConversionApprovalAsync(token);
                    if (!decision.Value) progress(new ExportProgress { PendingConversions = 2 });
                });
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var review = jobs.Read();
                Assert.Equal("AwaitingApproval", review.State);
                Assert.Throws<InvalidOperationException>(() => jobs.DecideConversions("stale", approved));
                jobs.DecideConversions(review.ConversionReviewId, approved);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(approved, decision);
                Assert.Equal(approved ? "Completed" : "Partial", jobs.Read().State);
                Assert.Equal(!approved, jobs.Read().SkippedConversionsByAdmin);
                if (!approved) Assert.Equal("Videos skipped at administrator request", jobs.Read().Stage);
                Assert.Null(jobs.Read().ConversionReviewId);
                Assert.Throws<InvalidOperationException>(() => jobs.DecideConversions(review.ConversionReviewId, approved));
            }
        }

        [Fact]
        public async Task ScheduledSkippedConversionsAreNotMarkedAsAnAdministratorDecision()
        {
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure")))
            {
                jobs.Start("Export", () => "", (progress, _) =>
                {
                    progress(new ExportProgress { PendingConversions = 2 });
                    return Task.CompletedTask;
                }, "Scheduled");
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Partial", jobs.Read().State);
                Assert.False(jobs.Read().SkippedConversionsByAdmin);
                Assert.Contains("remain for review", jobs.Read().Stage);
            }
        }

        [Fact]
        public async Task CancellationWhileAwaitingConversionApprovalReleasesGate()
        {
            var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure"),
                state => { if (state.State == "AwaitingApproval") waiting.TrySetResult(true); }))
            {
                var started = jobs.Start("Export", () => "", async (_, token) =>
                {
                    await jobs.WaitForConversionApprovalAsync(token);
                });
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                jobs.Cancel(started.Id);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Cancelled", jobs.Read().State);
                Assert.Equal(1, gate.CurrentCount);
                Assert.Null(jobs.Read().ConversionReviewId);
            }
        }

        [Theory]
        [InlineData("Export")]
        [InlineData("Direct")]
        public async Task CancellationKeepsTheGateUntilWorkStopsAndRejectsStaleJobIds(string mode)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure")))
            {
                var accepted = jobs.Start(mode, () => "", async (progress, token) =>
                {
                    progress(new ExportProgress { Stage = "Album complete", CompletedAlbums = 1 });
                    entered.SetResult(true);
                    await stop.Task;
                });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Throws<InvalidOperationException>(() => jobs.Cancel("stale-job"));
                Assert.Equal("Cancelling", jobs.Cancel(accepted.Id).State);
                Assert.Equal("Cancelling", jobs.Cancel(accepted.Id).State);
                Assert.Equal(0, gate.CurrentCount);
                Assert.Throws<InvalidOperationException>(() => jobs.Start("Direct", () => "", (_, __) => Task.CompletedTask));
                stop.SetResult(true);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Cancelled", jobs.Read().State);
                Assert.Equal(1, jobs.Read().CompletedAlbums);
                Assert.Null(jobs.Read().Error);
                Assert.Equal(1, gate.CurrentCount);
                Assert.Throws<InvalidOperationException>(() => jobs.Cancel(accepted.Id));
            }
        }

        [Fact]
        public async Task CancellationPersistenceFailureDoesNotLeaveAnUncancellableJob()
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure"), status =>
            {
                if (status.State == "Cancelling") throw new IOException("Cannot save cancellation.");
            }))
            {
                var accepted = jobs.Start("Direct", () => "", async (_, token) =>
                { entered.SetResult(true); await Task.Delay(Timeout.Infinite, token); });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Throws<IOException>(() => jobs.Cancel(accepted.Id));
                Assert.Equal("Running", jobs.Read().State);
                jobs.Dispose();
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Interrupted", jobs.Read().State);
            }
        }

        [Fact]
        public async Task ParameterFailuresIdentifyTheFieldWithoutClassifyingIndexErrorsAsSetupErrors()
        {
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => { }))
            {
                jobs.Start("Export", () => "", (_, __) => Task.FromException(new ArgumentException("Specify an absolute output directory.", "root")));
                await jobs.Work;
                Assert.Equal("OutputRoot", jobs.Read().SetupField);
                jobs.Start("Export", () => "", (_, __) => Task.FromException(new InvalidOperationException("Missing grouped index album.")));
                await jobs.Work;
                Assert.Null(jobs.Read().SetupField);
            }
        }
        [Theory]
        [InlineData(401, "ApiKey")]
        [InlineData(403, "ApiKey")]
        [InlineData(404, null)]
        [InlineData(503, null)]
        public void OnlyAuthenticationFailuresIdentifyTheApiKey(int status, string field)
        {
            Assert.Equal(field, OperationErrors.SetupField(new System.Net.Http.HttpRequestException("HTTP " + status)));
        }
        [Fact]
        public async Task JobKeepsRunningBetweenStatusReadsAndRejectsConcurrentStarts()
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure")))
            {
                var accepted = jobs.Start("Export", () => "", async (progress, token) =>
                {
                    progress(new ExportProgress
                    {
                        Stage = "Downloading",
                        Album = "Holiday",
                        Total = 2,
                        Counts = new ManagedResult { Added = 1 }
                    });
                    entered.SetResult(true);
                    await finish.Task;
                    token.ThrowIfCancellationRequested();
                    progress(new ExportProgress { Stage = "Finished", Total = 2, Counts = new ManagedResult { Added = 2 } });
                });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var status = jobs.Read();
                Assert.Equal(accepted.Id, status.Id);
                Assert.Equal("Running", status.State);
                Assert.Equal(1, status.Completed);
                Assert.Equal("Holiday", status.Album);
                status.State = "Fake page state";
                Assert.Equal("Running", jobs.Read().State);
                Assert.Throws<InvalidOperationException>(() => jobs.Start("Export", () => "", (_, __) => Task.CompletedTask));
                finish.SetResult(true);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Completed", jobs.Read().State);
                Assert.Equal(2, jobs.Read().Completed);
            }
        }

        [Fact]
        public async Task FailureIsReportedWithoutSecretsAndReleasesTheOperationGate()
        {
            var errors = new List<string>();
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, errors.Add))
            {
                jobs.Start("Export", () => "private-key", (_, __) =>
                    Task.FromException(new IOException("Cannot write private-key https://example.test/?key=private-key")));
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                var status = jobs.Read();
                Assert.Equal("Failed", status.State);
                Assert.Contains("filesystem", status.Error);
                Assert.DoesNotContain("private-key", status.Error);
                Assert.DoesNotContain("example.test", Assert.Single(errors));
                jobs.Start("Export", () => "", (_, __) => Task.CompletedTask);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Completed", jobs.Read().State);
            }
        }

        [Fact]
        public async Task PluginShutdownInterruptsWorkButPageReadsDoNot()
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure")))
            {
                jobs.Start("Export", () => "", async (_, token) =>
                {
                    entered.SetResult(true);
                    await Task.Delay(Timeout.Infinite, token);
                });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Running", jobs.Read().State);
                jobs.Dispose();
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Interrupted", jobs.Read().State);
                Assert.Contains("retained", jobs.Read().Error);
            }
        }

        [Fact]
        public async Task FailedPreparationDoesNotKeepTheGateOrPublishARunningJob()
        {
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure")))
            {
                Assert.Throws<ArgumentException>(() => jobs.Start("Export", () =>
                    throw new ArgumentException("Select albums"), (_, __) => Task.CompletedTask));
                Assert.Equal("Idle", jobs.Read().State);
                jobs.Start("Export", () => "", (_, __) => Task.CompletedTask);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Completed", jobs.Read().State);
            }
        }

        [Fact]
        public async Task SeparateModeHistoryPersistsAndDoesNotShareMutableSnapshots()
        {
            var saved = new List<RefreshStatus>();
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure"), state => saved.Add(state)))
            {
                jobs.Start("Export", () => "", (progress, _) =>
                {
                    progress(new ExportProgress { Total = 3, Counts = new ManagedResult { Added = 3 } });
                    progress(new ExportProgress { Stage = "Scanning library" });
                    return Task.CompletedTask;
                });
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                jobs.Start("Direct", () => "", (_, __) => Task.CompletedTask);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                var result = jobs.Read();
                Assert.Equal("Completed", result.ExportStatus.State);
                Assert.Equal(3, result.ExportStatus.Total);
                Assert.Equal("Completed", result.DirectStatus.State);
                result.ExportStatus.State = "mutated";
                Assert.Equal("Completed", jobs.Read().ExportStatus.State);
                Assert.Equal(4, saved.Count);
                Assert.Equal("Running", saved[0].State);
                Assert.Equal("Completed", saved[1].State);
                Assert.Null(saved[0].ExportStatus);
            }
        }

        [Fact]
        public async Task ResetReleasesCompletedWorkAndClearsAllModeHistory()
        {
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => { }))
            {
                jobs.Start("Export", () => "", (_, __) => Task.CompletedTask);
                var work = jobs.Work;
                await work.WaitAsync(TimeSpan.FromSeconds(5));
                jobs.ResetHistory();
                Assert.NotSame(work, jobs.Work);
                Assert.True(jobs.Work.IsCompletedSuccessfully);
                Assert.Equal("Idle", jobs.Read().State);
                Assert.Null(jobs.Read().ExportStatus);
                Assert.Null(jobs.Read().DirectStatus);
            }
        }

        [Fact]
        public async Task PersistenceFailuresAreNotReportedAsSuccessAndReleaseTheGate()
        {
            var errors = new List<string>();
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, errors.Add, state =>
            {
                if (state.State == "Completed") throw new IOException("Cannot save status");
            }))
            {
                jobs.Start("Export", () => "", (_, __) => Task.CompletedTask);
                await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Failed", jobs.Read().State);
                Assert.Contains("Could not save refresh status", jobs.Read().Error);
                Assert.Single(errors);
                Assert.True(gate.Wait(0));
                gate.Release();
            }
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => { }, _ => throw new IOException("Cannot persist start")))
            {
                Assert.Throws<IOException>(() => jobs.Start("Export", () => "", (_, __) => Task.CompletedTask));
                Assert.Equal("Idle", jobs.Read().State);
                Assert.True(gate.Wait(0));
                gate.Release();
            }
        }
    }
}
