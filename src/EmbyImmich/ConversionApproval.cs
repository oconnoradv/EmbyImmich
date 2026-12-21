using System;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyImmich
{
    internal sealed class ConversionApproval
    {
        private readonly bool scheduled;
        private readonly Func<CancellationToken, Task<bool>> ask;
        private bool? approved;

        internal ConversionApproval(bool scheduled, Func<CancellationToken, Task<bool>> ask)
        {
            this.scheduled = scheduled;
            this.ask = ask ?? throw new ArgumentNullException(nameof(ask));
        }

        internal int Skipped { get; private set; }
        internal bool SkippedByAdministrator => !scheduled && approved == false;

        internal bool CanVerifyCatalog(int conflicts) =>
            conflicts == 0 && (Skipped == 0 || SkippedByAdministrator);

        internal async Task<ManagedExport.VideoImportDecision> DecideAsync(bool requiresConversion, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!requiresConversion) return ManagedExport.VideoImportDecision.ImportOriginal;
            if (scheduled)
            {
                Skipped++;
                return ManagedExport.VideoImportDecision.Skip;
            }
            if (!approved.HasValue) approved = await ask(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (approved.Value) return ManagedExport.VideoImportDecision.QueueConversion;
            Skipped++;
            return ManagedExport.VideoImportDecision.Skip;
        }
    }
}
