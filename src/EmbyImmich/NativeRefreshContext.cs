using System;
using System.Collections.Concurrent;
using System.Threading;

namespace EmbyImmich
{
    internal static class NativeRefreshContext
    {
        private static readonly AsyncLocal<Scope> Current = new AsyncLocal<Scope>();
        internal static long Administrator => Current.Value?.Administrator ?? 0;
        internal static void AlbumRead(Guid album) => Current.Value?.AlbumsRead.TryAdd(album, 0);
        internal static Scope Enter(long administrator)
        {
            if (administrator <= 0) throw new UnauthorizedAccessException("An explicit administrator is required to refresh Direct content.");
            var scope = new Scope(administrator, Current.Value);
            Current.Value = scope;
            return scope;
        }
        internal sealed class Scope : IDisposable
        {
            private readonly Scope previous;
            internal long Administrator { get; }
            internal ConcurrentDictionary<Guid, byte> AlbumsRead { get; } = new ConcurrentDictionary<Guid, byte>();
            internal Scope(long administrator, Scope previous) { Administrator = administrator; this.previous = previous; }
            public void Dispose() => Current.Value = previous;
        }
    }
}
