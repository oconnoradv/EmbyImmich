using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyImmich
{
    internal static class VideoConversionBatch
    {
        internal static async Task RunAsync(ManagedExport managed,
            Func<string, string, Action<string>, CancellationToken, Task> convert,
            Func<CancellationToken, Task> scan, Action<ExportProgress> progress, CancellationToken token,
            IReadOnlyCollection<Guid> selectedAlbums = null)
        {
            if (managed == null) throw new ArgumentNullException(nameof(managed));
            if (convert == null) throw new ArgumentNullException(nameof(convert));
            if (scan == null) throw new ArgumentNullException(nameof(scan));
            if (progress == null) throw new ArgumentNullException(nameof(progress));
            if (await managed.IsConversionScanPendingAsync(token).ConfigureAwait(false))
            {
                progress(new ExportProgress { Stage = "Recovering converted video index" });
                await scan(token).ConfigureAwait(false);
                await managed.MarkConversionScanCompleteAsync(token).ConfigureAwait(false);
            }
            var queue = (await managed.GetPendingVideoConversionsAsync(token).ConfigureAwait(false))
                .Where(item => selectedAlbums == null || selectedAlbums.Contains(item.AlbumId)).ToArray();
            var completed = 0;
            foreach (var item in queue)
            {
                token.ThrowIfCancellationRequested();
                progress(new ExportProgress { Stage = "Converting approved video", Asset = item.AssetId.ToString("D"),
                    Total = queue.Length, Counts = new ManagedResult { Unchanged = completed } });
                await managed.ConvertPendingVideoAsync(item, convert, token).ConfigureAwait(false);
                completed++;
                token.ThrowIfCancellationRequested();
                progress(new ExportProgress { Stage = "Scanning converted video", Total = queue.Length,
                    Counts = new ManagedResult { Unchanged = completed } });
                await scan(token).ConfigureAwait(false);
                await managed.MarkConversionScanCompleteAsync(token).ConfigureAwait(false);
            }
        }
    }
}
