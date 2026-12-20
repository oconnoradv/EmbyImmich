using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.IO;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class AlbumIndexTests
    {
        [Fact]
        public async Task ScansThePhysicalDirectoryAndWaitsBeforeReturningIt()
        {
            var path = Path.Combine(Environment.CurrentDirectory, "albums");
            var physical = new Folder { Id = Guid.NewGuid(), InternalId = 10, Path = path };
            var library = Stub<ILibraryManager>.Create((method, arguments) =>
            {
                if (method.Name == "GetNewItemId")
                {
                    Assert.Equal(path, arguments[0]);
                    Assert.Equal(typeof(Folder), arguments[1]);
                    return physical.Id;
                }
                if (method.Name == "GetItemById")
                {
                    Assert.Equal(physical.Id, arguments[0]);
                    return physical;
                }
                throw new InvalidOperationException(method.Name);
            });
            var fileSystem = Stub<IFileSystem>.Create((_, __) => null);
            var release = new TaskCompletionSource();
            var entered = new TaskCompletionSource();
            var scan = AlbumIndex.ScanAsync(library, fileSystem, path, CancellationToken.None,
                async (target, options, token) =>
                {
                    Assert.Same(physical, target);
                    Assert.NotNull(options);
                    Assert.Equal(CancellationToken.None, token);
                    entered.SetResult();
                    await release.Task;
                });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(scan.IsCompleted);
            release.SetResult();
            Assert.Same(physical, await scan);
        }

        [Fact]
        public async Task MissingOrMismatchedPhysicalRootsCannotProduceScanSuccess()
        {
            var path = Path.Combine(Environment.CurrentDirectory, "albums");
            var physical = new Folder { Id = Guid.NewGuid(), Path = path + "-different" };
            var fileSystem = Stub<IFileSystem>.Create((_, __) => null);
            foreach (var root in new Folder[] { null, physical })
            {
                var library = Stub<ILibraryManager>.Create((method, _) =>
                    method.Name == "GetNewItemId" ? physical.Id :
                    method.Name == "GetItemById" ? root : throw new InvalidOperationException(method.Name));
                await Assert.ThrowsAsync<InvalidOperationException>(() => AlbumIndex.ScanAsync(
                    library, fileSystem, path, CancellationToken.None, (_, __, ___) => throw new Exception("Must not scan")));
            }
        }
    }
}
