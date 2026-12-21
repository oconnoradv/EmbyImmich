using System;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyImmich
{
    public sealed class RefreshStatus
    {
        public string Id { get; set; }
        public string Operation { get; set; }
        public string Origin { get; set; } = "Manual";
        public DateTimeOffset? ExportScheduleNextAt { get; set; }
        public string ExportScheduleMessage { get; set; }
        public string State { get; set; } = "Idle";
        public string Stage { get; set; }
        public string Album { get; set; }
        public string Asset { get; set; }
        public int Completed { get; set; }
        public int Total { get; set; }
        public int Added { get; set; }
        public int Updated { get; set; }
        public int Unchanged { get; set; }
        public int Conflicts { get; set; }
        public int Removed { get; set; }
        public string Error { get; set; }
        public string SetupField { get; set; }
        public string MediaVerification { get; set; }
        public string ConversionReviewId { get; set; }
        public int PendingConversions { get; set; }
        public bool SkippedConversionsByAdmin { get; set; }
        public int QueuedConversions { get; set; }
        public bool CanResume { get; set; }
        public int CompletedAlbums { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public RefreshStatus ExportStatus { get; set; }
        public RefreshStatus DirectStatus { get; set; }
        public RefreshStatus ConversionStatus { get; set; }
        public bool ConversionPaused { get; set; }
        public bool IsCombined { get; set; }
        public string PendingOperation { get; set; }
        internal RefreshStatus Copy(bool includeHistory = true)
        {
            var copy = (RefreshStatus)MemberwiseClone();
            copy.ExportStatus = includeHistory ? ExportStatus?.Copy(false) : null;
            copy.DirectStatus = includeHistory ? DirectStatus?.Copy(false) : null;
            copy.ConversionStatus = includeHistory ? ConversionStatus?.Copy(false) : null;
            return copy;
        }
    }

    internal sealed class ExportProgress
    {
        internal string Stage { get; set; }
        internal string Album { get; set; }
        internal string Asset { get; set; }
        internal int Total { get; set; }
        internal ManagedResult Counts { get; set; }
        internal string MediaVerification { get; set; }
        internal int CompletedAlbums { get; set; }
        internal int PendingConversions { get; set; }
        internal int QueuedConversions { get; set; }
    }

    internal sealed class RefreshJobs : IDisposable
    {
        private readonly object sync = new object();
        private readonly SemaphoreSlim gate;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly Action<string> logError;
        private readonly Action<RefreshStatus> persist;
        private RefreshStatus status = new RefreshStatus();
        private RefreshStatus exportStatus;
        private RefreshStatus directStatus;
        private Task work = Task.CompletedTask;
        private bool disposed;
        private CancellationHandle active;
        private bool userCancelled;
        private TaskCompletionSource<bool> conversionDecision;

        internal RefreshJobs(SemaphoreSlim gate, Action<string> logError,
            Action<RefreshStatus> persist = null, RefreshStatus initial = null)
        {
            this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
            this.logError = logError ?? throw new ArgumentNullException(nameof(logError));
            this.persist = persist;
            if (initial != null)
            {
                status = initial.Copy(false);
                exportStatus = initial.ExportStatus?.Copy(false);
                directStatus = initial.DirectStatus?.Copy(false);
            }
        }
        internal RefreshStatus Read()
        {
            lock (sync)
            {
                var copy = status.Copy(false);
                copy.ExportStatus = exportStatus?.Copy(false);
                copy.DirectStatus = directStatus?.Copy(false);
                return copy;
            }
        }
        internal void ResetHistory(RefreshStatus initial = null)
        {
            lock (sync)
            {
                if (status.State == "Running" || status.State == "Cancelling" || status.State == "AwaitingApproval") throw new InvalidOperationException("Wait for the refresh before resetting settings.");
                status = initial?.Copy(false) ?? new RefreshStatus();
                exportStatus = initial?.ExportStatus?.Copy(false);
                directStatus = initial?.DirectStatus?.Copy(false);
                work = Task.CompletedTask;
                userCancelled = false;
                conversionDecision = null;
            }
        }
        internal Task Work { get { lock (sync) return work; } }

        internal RefreshStatus Cancel(string id)
        {
            CancellationHandle cancellation;
            RefreshStatus result;
            lock (sync)
            {
                if (string.IsNullOrWhiteSpace(id) || status.Id != id)
                    throw new InvalidOperationException("The active refresh changed. Reload its status before cancelling.");
                if (status.State != "Running" && status.State != "Cancelling" && status.State != "AwaitingApproval")
                    throw new InvalidOperationException("This refresh is no longer active.");
                if (status.State == "Cancelling") return Read();
                var before = status.Copy(false);
                status.State = "Cancelling";
                status.Stage = "Cancelling; waiting for server work to stop";
                try { persist?.Invoke(status.Copy(false)); }
                catch { status = before; throw; }
                userCancelled = true;
                UpdateHistory();
                cancellation = active;
                cancellation.Signalling = true;
                result = Read();
            }
            try { cancellation.Source.Cancel(); }
            finally
            {
                lock (sync)
                {
                    cancellation.Signalling = false;
                    if (cancellation.Finished) cancellation.Source.Dispose();
                }
            }
            return result;
        }

        internal async Task<bool> WaitForConversionApprovalAsync(CancellationToken token)
        {
            TaskCompletionSource<bool> decision;
            lock (sync)
            {
                token.ThrowIfCancellationRequested();
                if (status.State != "Running" || conversionDecision != null)
                    throw new InvalidOperationException("The refresh cannot request conversion approval now.");
                var previous = status.Copy(false);
                status.State = "AwaitingApproval";
                status.ConversionReviewId = Guid.NewGuid().ToString("N");
                status.Stage = "Videos need conversion. Approve conversion for all affected videos or skip them all.";
                decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                conversionDecision = decision;
                try { persist?.Invoke(status.Copy(false)); }
                catch { status = previous; conversionDecision = null; throw; }
                UpdateHistory();
            }
            try
            {
                using (token.Register(() => decision.TrySetCanceled()))
                {
                    var approved = await decision.Task.ConfigureAwait(false);
                    lock (sync)
                    {
                        token.ThrowIfCancellationRequested();
                        status.State = "Running";
                        status.SkippedConversionsByAdmin = !approved;
                        status.Stage = approved ? "Conversion approved" : "Skipping videos that need conversion";
                        status.ConversionReviewId = null;
                        persist?.Invoke(status.Copy(false));
                        UpdateHistory();
                    }
                    return approved;
                }
            }
            finally { lock (sync) { if (conversionDecision == decision) conversionDecision = null; } }
        }

        internal void DecideConversions(string reviewId, bool approved)
        {
            lock (sync)
            {
                if (status.State != "AwaitingApproval" || string.IsNullOrEmpty(reviewId) ||
                    status.ConversionReviewId != reviewId || conversionDecision == null ||
                    !conversionDecision.TrySetResult(approved))
                    throw new InvalidOperationException("The conversion review changed. Refresh its status before deciding.");
            }
        }

        internal RefreshStatus StartBoth(Func<string> prepare,
            Func<Action<ExportProgress>, CancellationToken, Task> export,
            Func<Action<ExportProgress>, CancellationToken, Task> direct)
        {
            if (prepare == null) throw new ArgumentNullException(nameof(prepare));
            if (export == null) throw new ArgumentNullException(nameof(export));
            if (direct == null) throw new ArgumentNullException(nameof(direct));
            string secret = null;
            return Start("Export", () => secret = prepare(), async (progress, token) =>
            {
                Exception exportError = null;
                try { await export(progress, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (UnauthorizedAccessException) { throw; }
                catch (HttpRequestException error) when (OperationErrors.SetupField(error) == "ApiKey") { throw; }
                catch (Exception error) { exportError = error; }
                lock (sync)
                {
                    token.ThrowIfCancellationRequested();
                    if (userCancelled) throw new OperationCanceledException(token);
                    var completed = status.Copy(false);
                    completed.State = exportError != null ? "Failed" : completed.PendingConversions > 0 ? "Partial" : "Completed";
                    completed.Stage = exportError != null ? completed.Stage : completed.PendingConversions > 0 ?
                        completed.SkippedConversionsByAdmin ? "Videos skipped at administrator request" :
                        "Import incomplete; videos needing conversion remain for review" : "Complete";
                    completed.Error = exportError == null ? null : OperationErrors.Describe(exportError, secret);
                    completed.SetupField = exportError == null ? null : OperationErrors.SetupField(exportError);
                    completed.PendingOperation = null;
                    completed.ConversionReviewId = null;
                    completed.FinishedAt = DateTimeOffset.UtcNow;
                    persist?.Invoke(completed.Copy(false));
                    exportStatus = completed;
                    status = new RefreshStatus
                    {
                        Id = completed.Id, Operation = "Direct", State = "Running", Stage = "Preparing",
                        StartedAt = DateTimeOffset.UtcNow, Origin = "Manual", IsCombined = true
                    };
                    persist?.Invoke(status.Copy(false));
                    UpdateHistory();
                }
                if (exportError != null)
                    logError(OperationErrors.Describe(exportError, secret) + "\n" +
                        exportError.GetType().FullName + "\n" + exportError.StackTrace);
                token.ThrowIfCancellationRequested();
                await direct(progress, token).ConfigureAwait(false);
            }, "Manual", true);
        }

        internal RefreshStatus Start(string operation, Func<string> prepare,
            Func<Action<ExportProgress>, CancellationToken, Task> run, string origin = "Manual", bool combined = false)
        {
            if (run == null) throw new ArgumentNullException(nameof(run));
            if (prepare == null) throw new ArgumentNullException(nameof(prepare));
            lock (sync)
            {
                if (disposed) throw new InvalidOperationException("The plugin is stopping. Restart Emby before refreshing.");
                if (!gate.Wait(0)) throw new InvalidOperationException("An export, refresh, or settings change is already running. Read the current refresh status.");
                string secret;
                try { secret = prepare(); }
                catch { gate.Release(); throw; }
                var next = new RefreshStatus
                {
                    Id = Guid.NewGuid().ToString("N"), Operation = operation, State = "Running",
                    Stage = "Preparing", StartedAt = DateTimeOffset.UtcNow, Origin = origin,
                    IsCombined = combined, PendingOperation = combined ? "Direct" : null
                };
                try { persist?.Invoke(next.Copy(false)); }
                catch { gate.Release(); throw; }
                status = next;
                userCancelled = false;
                active = new CancellationHandle { Source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token) };
                var handle = active;
                var cancellation = handle.Source;
                UpdateHistory();
                work = Task.Run(async () =>
                {
                    string failure = null;
                    string failureLog = null;
                    try
                    {
                        await run(Report, cancellation.Token).ConfigureAwait(false);
                        lock (sync)
                        {
                            if (userCancelled || cancellation.IsCancellationRequested) throw new OperationCanceledException(cancellation.Token);
                            status.State = status.PendingConversions > 0 ? "Partial" : "Completed";
                            status.Stage = status.PendingConversions > 0
                                ? status.SkippedConversionsByAdmin ? "Videos skipped at administrator request" :
                                    "Import incomplete; videos needing conversion remain for review" : "Complete";
                        }
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested || CancellationRequested())
                    {
                        lock (sync)
                        {
                            status.State = userCancelled ? "Cancelled" : "Interrupted";
                            status.Stage = userCancelled ? "Cancelled; completed albums retained" : "Interrupted";
                            status.Error = userCancelled ? null : "Emby stopped the refresh. Completed files were retained; resume after restarting.";
                            status.CanResume = true;
                        }
                    }
                    catch (Exception error)
                    {
                        failure = OperationErrors.Describe(error, secret);
                        failureLog = failure + "\n" + error.GetType().FullName + "\n" + error.StackTrace;
                        lock (sync) { status.State = "Failed"; status.Error = failure; status.SetupField = OperationErrors.SetupField(error); }
                    }
                    finally
                    {
                        try
                        {
                            lock (sync)
                            {
                                status.ConversionReviewId = null;
                                status.FinishedAt = DateTimeOffset.UtcNow;
                                try { persist?.Invoke(status.Copy(false)); }
                                catch (Exception error)
                                {
                                    status.State = "Failed";
                                    status.Error = "Could not save refresh status: " + OperationErrors.Describe(error, secret);
                                    failureLog = status.Error + "\n" + error.GetType().FullName + "\n" + error.StackTrace;
                                }
                                UpdateHistory();
                            }
                        }
                        finally
                        {
                            lock (sync)
                            {
                                handle.Finished = true;
                                if (active == handle) active = null;
                                if (!handle.Signalling) cancellation.Dispose();
                            }
                            gate.Release();
                        }
                    }
                    if (failureLog != null) logError(failureLog);
                });
                return status.Copy();
            }
        }

        private void UpdateHistory()
        {
            if (status.Operation == "Direct") directStatus = status.Copy(false);
            else exportStatus = status.Copy(false);
        }

        private void Report(ExportProgress progress)
        {
            lock (sync)
            {
                if (status.State != "Cancelling") status.Stage = progress.Stage;
                status.CompletedAlbums = Math.Max(status.CompletedAlbums, progress.CompletedAlbums);
                status.PendingConversions = Math.Max(status.PendingConversions, progress.PendingConversions);
                status.QueuedConversions = Math.Max(status.QueuedConversions, progress.QueuedConversions);
                status.Album = progress.Album;
                status.Asset = progress.Asset;
                if (progress.MediaVerification != null) status.MediaVerification = progress.MediaVerification;
                if (progress.Total > 0 || status.Completed == 0) status.Total = progress.Total;
                if (progress.Counts == null) { UpdateHistory(); return; }
                status.Added = progress.Counts.Added;
                status.Updated = progress.Counts.Updated;
                status.Unchanged = progress.Counts.Unchanged;
                status.Conflicts = progress.Counts.Conflicts;
                status.Removed = progress.Counts.Removed;
                status.Completed = status.Added + status.Updated + status.Unchanged + status.Conflicts + status.Removed;
                UpdateHistory();
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                lifetime.Cancel();
                work.ContinueWith(_ => lifetime.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        private bool CancellationRequested() { lock (sync) return userCancelled; }
        private sealed class CancellationHandle
        {
            internal CancellationTokenSource Source;
            internal bool Signalling;
            internal bool Finished;
        }
    }

    internal static class OperationErrors
    {
        internal static string SetupField(Exception error)
        {
            var argument = error as ArgumentException;
            if (argument?.ParamName == "root") return "OutputRoot";
            if (argument?.ParamName == "server") return "ServerUrl";
            if (argument?.ParamName == "apiKey") return "ApiKey";
            if (error is UriFormatException) return "ServerUrl";
            if (error is HttpRequestException && Regex.IsMatch(error.Message, @"\bHTTP (401|403)\b")) return "ApiKey";
            if (error is DirectoryNotFoundException && error.Message == "The output directory must already exist.")
                return "OutputRoot";
            if (error is InvalidOperationException && (error.Message == "The output path must not contain symbolic links or junctions." ||
                error.Message == "The output directory must be empty.")) return "OutputRoot";
            return null;
        }
        internal static string Describe(Exception error, string secret)
        {
            var message = error.Message ?? "";
            if (!string.IsNullOrEmpty(secret)) message = message.Replace(secret, "[redacted]");
            message = Regex.Replace(message, @"https?://\S+", "[server URL]", RegexOptions.IgnoreCase);
            message = Regex.Replace(message, @"[\r\n\t]+", " ");
            if (message.Length > 700) message = message.Substring(0, 700);
            if (error is HttpRequestException)
                return "Immich connection/download failed: " + message + " Check the saved URL, read/download permissions, and server connectivity. Completed files were retained.";
            if (error is UnauthorizedAccessException || error is ArgumentException ||
                error is InvalidOperationException || error is InvalidDataException)
                return message;
            if (error is IOException)
                return "Export filesystem error: " + message + " Check the output directory, write permissions, and free space. Completed files were retained.";
            return "Unexpected " + error.GetType().Name + " during refresh. Check the Emby log. Completed files were retained.";
        }
    }
}
