using System;
using System.IO;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class RefreshCheckpointsTests
    {
        [Fact]
        public void CompletedAlbumsSurviveRestartButNotRelevantSettingsChanges()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-checkpoints-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "checkpoints.json");
            try
            {
                var config = new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "private-test-key",
                    AlbumIds = Guid.NewGuid().ToString(), OutputRoot = directory };
                var store = new RefreshCheckpoints(path);
                var run = store.Begin(config, "Export", 42);
                var first = Guid.NewGuid(); var incomplete = Guid.NewGuid();
                store.CompleteAlbum("Export", run, first, "fingerprint");
                var restarted = new RefreshCheckpoints(path);
                var retained = restarted.Begin(config, "Export", 42);
                Assert.Contains(first, retained.Albums.Keys); Assert.DoesNotContain(incomplete, retained.Albums.Keys);
                Assert.DoesNotContain(config.ApiKey, File.ReadAllText(path));
                config.ExportRefreshTime = "10:00";
                Assert.Contains(first, restarted.Begin(config, "Export", 42).Albums.Keys);
                Assert.False(restarted.HasPending(config, "Export", 43));
                config.NormalizeExportVideos = false;
                Assert.False(restarted.HasPending(config, "Export", 42));
                Assert.Empty(restarted.Begin(config, "Export", 42).Albums);
                restarted.Finish("Export");
                Assert.False(restarted.HasPending(config, "Export", 42));
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public void FingerprintsIgnoreOrderingButRequireVersionEvidenceBeforeSkipping()
        {
            var album = new ImmichAlbum(Guid.NewGuid(), "Holiday", 2, null);
            var first = new ImmichAsset { Id = Guid.NewGuid(), Type = "IMAGE", OriginalFileName = "photo.jpg", Checksum = "version-one" };
            var second = new ImmichAsset { Id = Guid.NewGuid(), Type = "VIDEO", OriginalFileName = "movie.mp4", UpdatedAt = "2026-12-19" };
            var fingerprint = RefreshCheckpoints.Inventory(album, new[] { first, second });
            Assert.Equal(fingerprint, RefreshCheckpoints.Inventory(album, new[] { second, first }));
            Assert.True(RefreshCheckpoints.HasVersions(new[] { first, second }));
            first.Checksum = "version-two";
            Assert.NotEqual(fingerprint, RefreshCheckpoints.Inventory(album, new[] { first, second }));
            first.Checksum = null;
            Assert.False(RefreshCheckpoints.HasVersions(new[] { first, second }));
        }
    }
}
