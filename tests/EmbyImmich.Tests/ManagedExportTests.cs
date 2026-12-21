using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class ManagedExportTests
    {
        private static readonly Guid Album = Guid.Parse("a1111111-1111-4111-8111-111111111111");
        private static readonly Guid Image = Guid.Parse("b1111111-1111-4111-8111-111111111111");
        private static readonly Guid Other = Guid.Parse("c1111111-1111-4111-8111-111111111111");
        private static readonly CancellationToken Token = CancellationToken.None;

        [Fact]
        public async Task ConversionReplacesOnlySpecifiedManagedExportAndKeepsVersionedRefreshUnchanged()
        {
            using (var fixture = new Fixture { IncludeChecksum = true, VideoExtension = ".mov" })
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Assets[Image] = "photo";
                fixture.Managed.Initialize(true); await fixture.Apply();
                var downloads = 0; fixture.OnOriginal = _ => downloads++;
                var converted = await fixture.Managed.ConvertManagedVideoAsync(Album, Other, (input, output, report, token) =>
                {
                    Assert.Equal(fixture.VideoPath(Other), input);
                    Assert.EndsWith(".partial.mp4", output);
                    Assert.Equal("original", File.ReadAllText(input));
                    report("encoding"); File.WriteAllText(output, "converted"); return Task.CompletedTask;
                }, Token);
                Assert.Equal(Path.ChangeExtension(fixture.VideoPath(Other), ".mp4"), converted);
                Assert.False(File.Exists(fixture.VideoPath(Other)));
                Assert.Equal("converted", File.ReadAllText(converted));
                Assert.Equal("photo", File.ReadAllText(fixture.ImagePath(Image)));
                Assert.Equal("original", fixture.Assets[Other]);
                var record = fixture.ReadManifest().Files.Single(file => file.AssetId == Other);
                Assert.Equal(".mov", record.SourceExtension); Assert.Equal(".mp4", record.Extension);
                Assert.Equal(Hash("original"), record.SourceHash); Assert.Equal(Hash("converted"), record.Hash);
                Assert.Equal("original", record.RemoteVersion);
                Assert.Equal(2, (await fixture.Apply()).Unchanged); Assert.Equal(0, downloads);
                Assert.True(await fixture.Managed.VerifyRetainedAlbumAsync(Album,
                    new[] { new ImmichAsset { Id = Other, Type = "VIDEO", OriginalFileName = "video.mov", Checksum = "original" } }, true, Token));
                fixture.Assets[Other] = "new original";
                Assert.Equal(1, (await fixture.Apply()).Updated);
                Assert.Equal("new original", File.ReadAllText(fixture.VideoPath(Other)));
                Assert.False(File.Exists(converted));
                Assert.Null(fixture.ReadManifest().Files.Single(file => file.AssetId == Other).SourceHash);
            }
        }

        [Fact]
        public async Task UnversionedConvertedSourceIsComparedWithDownloadedOriginalNotConvertedBytes()
        {
            using (var fixture = new Fixture { VideoExtension = ".mov" })
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var converted = await fixture.Managed.ConvertManagedVideoAsync(Album, Other, WriteConverted, Token);
                Assert.Equal(1, (await fixture.Apply()).Unchanged);
                Assert.Equal(1, (await fixture.Apply()).Unchanged);
                Assert.Equal("converted", File.ReadAllText(converted));
                File.WriteAllText(converted, "local edit");
                Assert.Equal(1, (await fixture.Apply()).Conflicts);
                Assert.Equal("local edit", File.ReadAllText(converted));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CancelledOrFailedConversionRetainsExportAndDurableApproval(bool cancel)
        {
            using (var fixture = new Fixture())
            using (var cancellation = new CancellationTokenSource())
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                await fixture.Managed.MarkVideoConversionPendingAsync(Album, Other, Token);
                string temporary = null;
                var operation = fixture.Managed.ConvertManagedVideoAsync(Album, Other, (input, output, report, token) =>
                {
                    temporary = output; File.WriteAllText(output, "incomplete");
                    if (cancel) { cancellation.Cancel(); return Task.CompletedTask; }
                    throw new IOException("encoder failed");
                }, cancellation.Token);
                if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
                else await Assert.ThrowsAsync<IOException>(() => operation);
                Assert.False(File.Exists(temporary)); Assert.Equal("original", File.ReadAllText(fixture.VideoPath(Other)));
                var pending = Assert.Single(await fixture.Managed.GetPendingVideoConversionsAsync(Token));
                Assert.Equal(Other, pending.AssetId); Assert.Equal(Hash("original"), pending.Hash);
                Assert.Null(fixture.ReadManifest().Files.Single().Pending);
            }
        }

        [Theory]
        [InlineData("modified")]
        [InlineData("unmanaged")]
        [InlineData("destination")]
        [InlineData("during")]
        [InlineData("playback")]
        public async Task ConversionNeverOverwritesModifiedOrUnmanagedContent(string conflict)
        {
            using (var fixture = new Fixture { VideoExtension = ".mov" })
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var path = fixture.VideoPath(Other);
                string protectedPath = path;
                if (conflict == "modified") File.WriteAllText(path, "local edit");
                if (conflict == "unmanaged")
                {
                    var manifest = fixture.ReadManifest(); manifest.Files.Clear(); fixture.WriteManifest(manifest);
                }
                if (conflict == "destination")
                {
                    protectedPath = Path.ChangeExtension(path, ".mp4"); File.WriteAllText(protectedPath, "local edit");
                }
                if (conflict == "playback")
                {
                    await fixture.Managed.NormalizeAlbumAsync(Album, WriteConverted, Token);
                    protectedPath = Assert.Single(ManagedExport.PlaybackSources(fixture.Root, true)).Value;
                    File.WriteAllText(protectedPath, "local edit");
                }
                var calls = 0;
                var operation = fixture.Managed.ConvertManagedVideoAsync(Album, Other, (input, output, report, token) =>
                {
                    calls++; File.WriteAllText(input, "local edit"); File.WriteAllText(output, "converted"); return Task.CompletedTask;
                }, Token);
                if (conflict == "unmanaged") await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
                else await Assert.ThrowsAsync<IOException>(() => operation);
                Assert.Equal(conflict == "during" ? 1 : 0, calls);
                Assert.Equal(conflict == "unmanaged" ? "original" : "local edit", File.ReadAllText(protectedPath));
                Assert.Empty(Directory.GetFiles(fixture.Root, "*.partial.mp4", SearchOption.AllDirectories));
            }
        }

        [Fact]
        public async Task ConversionRemovesOwnedLegacyPlaybackCopyUsingItsOldExtensionIdentity()
        {
            using (var fixture = new Fixture { VideoExtension = ".mov" })
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                await fixture.Managed.NormalizeAlbumAsync(Album, WriteConverted, Token);
                var playback = Assert.Single(ManagedExport.PlaybackSources(fixture.Root, true)).Value;
                var converted = await fixture.Managed.ConvertManagedVideoAsync(Album, Other, WriteConverted, Token);
                Assert.False(File.Exists(playback)); Assert.Empty(ManagedExport.PlaybackSources(fixture.Root, true));
                await ManagedExport.DeleteAlbumAsync(fixture.Root, Album, Token);
                Assert.False(File.Exists(converted));
            }
        }

        [Theory]
        [InlineData(".mp4", true, false)]
        [InlineData(".mov", true, false)]
        [InlineData(".mov", true, true)]
        [InlineData(".mov", false, false)]
        public async Task InterruptedConversionPublicationRecoversOwnershipOrRetainsUnpublishedOriginal(
            string extension, bool published, bool sourceRemoved)
        {
            using (var fixture = new Fixture { IncludeChecksum = true, VideoExtension = extension })
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var manifest = fixture.ReadManifest(); var record = manifest.Files.Single();
                record.Pending = "convert"; record.TempId = Guid.NewGuid().ToString("N");
                record.NextExtension = ".mp4"; record.NextHash = Hash("converted");
                var temporary = Path.Combine(Path.GetDirectoryName(fixture.VideoPath(Other)), "." + record.TempId + ".partial.mp4");
                if (published) File.WriteAllText(Path.ChangeExtension(fixture.VideoPath(Other), ".mp4"), "converted");
                else File.WriteAllText(temporary, "converted");
                if (sourceRemoved) File.Delete(fixture.VideoPath(Other));
                fixture.WriteManifest(manifest);
                await fixture.Preview();
                record = fixture.ReadManifest().Files.Single();
                Assert.Null(record.Pending); Assert.False(File.Exists(temporary));
                Assert.Equal(published ? Hash("converted") : Hash("original"), record.Hash);
                Assert.Equal(published ? ".mp4" : extension, record.Extension);
                Assert.Equal("original", record.RemoteVersion);
                Assert.Equal(1, (await fixture.Apply()).Unchanged);
                if (published && extension != ".mp4") Assert.False(File.Exists(fixture.VideoPath(Other)));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task InterruptedConversionConflictsRetainFilesAndJournal(bool modifiedTemporary)
        {
            using (var fixture = new Fixture { VideoExtension = ".mov" })
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var manifest = fixture.ReadManifest(); var record = manifest.Files.Single();
                record.Pending = "convert"; record.TempId = Guid.NewGuid().ToString("N");
                record.NextExtension = ".mp4"; record.NextHash = Hash("converted");
                var temporary = Path.Combine(Path.GetDirectoryName(fixture.VideoPath(Other)), "." + record.TempId + ".partial.mp4");
                File.WriteAllText(temporary, modifiedTemporary ? "local edit" : "converted");
                var destination = Path.ChangeExtension(fixture.VideoPath(Other), ".mp4");
                File.WriteAllText(destination, modifiedTemporary ? "converted" : "local edit");
                fixture.WriteManifest(manifest);
                await Assert.ThrowsAsync<IOException>(() => fixture.Preview());
                Assert.Equal("original", File.ReadAllText(fixture.VideoPath(Other)));
                Assert.True(File.Exists(destination)); Assert.True(File.Exists(temporary));
                Assert.Equal("convert", fixture.ReadManifest().Files.Single().Pending);
            }
        }

        [Fact]
        public async Task PendingConversionApprovalIsDurableAndBoundToTheImportedVersion()
        {
            using (var fixture = new Fixture { IncludeChecksum = true })
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                await fixture.Managed.MarkVideoConversionPendingAsync(Album, Other, Token);
                var restarted = new ManagedExport(fixture.Client, fixture.Root);
                var approval = Assert.Single(await restarted.GetPendingVideoConversionsAsync(Token));
                Assert.Equal("original", approval.RemoteVersion);
                fixture.Assets[Other] = "new version"; await fixture.Apply();
                Assert.Empty(await restarted.GetPendingVideoConversionsAsync(Token));
                await Assert.ThrowsAsync<IOException>(() => restarted.ConvertPendingVideoAsync(approval, WriteConverted, Token));
                Assert.Equal("new version", File.ReadAllText(fixture.VideoPath(Other)));
                await restarted.MarkVideoConversionPendingAsync(Album, Other, Token);
                approval = Assert.Single(await restarted.GetPendingVideoConversionsAsync(Token));
                await restarted.ConvertPendingVideoAsync(approval, WriteConverted, Token);
                Assert.Empty(await restarted.GetPendingVideoConversionsAsync(Token));
            }
        }

        private static Task WriteConverted(string input, string output, Action<string> report, CancellationToken token)
        {
            File.WriteAllText(output, "converted"); return Task.CompletedTask;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(0)]
        public async Task ImportDecisionClassifiesTemporaryVideoAndDurablyQueuesOnlyPublishedApprovedFiles(int value)
        {
            var decision = (ManagedExport.VideoImportDecision)value;
            using (var fixture = new Fixture { IncludeChecksum = true })
            {
                fixture.Assets[Image] = "photo"; fixture.Assets[Other] = "video"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true);
                var preview = await fixture.Preview(); var calls = 0;
                var result = await fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, null, Token,
                    (album, asset, temporary, token) =>
                    {
                        calls++; Assert.Equal(Album, album); Assert.Equal(Other, asset);
                        Assert.Equal("video", File.ReadAllText(temporary)); Assert.False(File.Exists(fixture.VideoPath(Other)));
                        return Task.FromResult(decision);
                    });
                Assert.Equal(1, calls); Assert.True(File.Exists(fixture.ImagePath(Image)));
                Assert.Equal(decision == ManagedExport.VideoImportDecision.Skip ? 1 : 0, result.Skipped);
                Assert.Equal(decision != ManagedExport.VideoImportDecision.Skip, File.Exists(fixture.VideoPath(Other)));
                var restarted = new ManagedExport(fixture.Client, fixture.Root);
                var pending = await restarted.GetPendingVideoConversionsAsync(Token);
                if (decision == ManagedExport.VideoImportDecision.QueueConversion)
                {
                    Assert.Equal("video", Assert.Single(pending).RemoteVersion);
                    Assert.Equal(Hash("video"), Assert.Single(pending).Hash);
                }
                else Assert.Empty(pending);
                Assert.Empty(Directory.GetFiles(fixture.Root, "*.partial", SearchOption.AllDirectories));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ExistingUnconvertedVideoIsReviewedWithoutDeletingIt(bool approve)
        {
            using (var fixture = new Fixture { IncludeChecksum = true })
            {
                fixture.Assets[Other] = "video"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var preview = await fixture.Preview();
                var result = await fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, null, Token,
                    (_, __, path, ___) =>
                    {
                        Assert.Equal("video", File.ReadAllText(path));
                        return Task.FromResult(approve ? ManagedExport.VideoImportDecision.QueueConversion : ManagedExport.VideoImportDecision.Skip);
                    });
                Assert.Equal("video", File.ReadAllText(fixture.VideoPath(Other)));
                Assert.Equal(approve ? 0 : 1, result.Skipped);
                Assert.Equal(approve ? 1 : 0, (await fixture.Managed.GetPendingVideoConversionsAsync(Token)).Count);
            }
        }

        [Fact]
        public async Task ConversionBatchRetriesAnInterruptedIndexScanWithoutReencoding()
        {
            using (var fixture = new Fixture { IncludeChecksum = true })
            {
                fixture.Assets[Other] = "video"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                await fixture.Managed.MarkVideoConversionPendingAsync(Album, Other, Token);
                var conversions = 0;
                Task Convert(string input, string output, Action<string> report, CancellationToken token)
                {
                    conversions++;
                    File.WriteAllText(output, "converted");
                    return Task.CompletedTask;
                }
                await Assert.ThrowsAsync<IOException>(() => VideoConversionBatch.RunAsync(fixture.Managed, Convert,
                    _ => Task.FromException(new IOException("Scan failed.")), _ => { }, Token));
                Assert.Equal(1, conversions);
                Assert.True(await fixture.Managed.HasPendingVideoConversionWorkAsync(Token));
                Assert.Empty(await fixture.Managed.GetPendingVideoConversionsAsync(Token));
                var scans = 0;
                await VideoConversionBatch.RunAsync(fixture.Managed, Convert,
                    _ => { scans++; return Task.CompletedTask; }, _ => { }, Token);
                Assert.Equal(1, conversions);
                Assert.Equal(1, scans);
                Assert.False(await fixture.Managed.HasPendingVideoConversionWorkAsync(Token));
            }
        }

        [Fact]
        public async Task DeselectedAlbumDoesNotStartItsApprovedConversion()
        {
            using (var fixture = new Fixture { IncludeChecksum = true })
            {
                fixture.Assets[Other] = "video"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                await fixture.Managed.MarkVideoConversionPendingAsync(Album, Other, Token);
                Assert.False(await fixture.Managed.HasPendingVideoConversionWorkAsync(Token, Array.Empty<Guid>()));
                await VideoConversionBatch.RunAsync(fixture.Managed, (_, __, ___, ____) =>
                    throw new InvalidOperationException("Deselected video must not be converted."),
                    _ => throw new InvalidOperationException("No scan is required."), _ => { }, Token, Array.Empty<Guid>());
                Assert.Equal("video", File.ReadAllText(fixture.VideoPath(Other)));
                Assert.Single(await fixture.Managed.GetPendingVideoConversionsAsync(Token));
            }
        }

        [Fact]
        public async Task ScheduledSkipCanBeReviewedAndConvertedOnAManualImport()
        {
            using (var fixture = new Fixture { IncludeChecksum = true, VideoExtension = ".mov" })
            using (var gate = new SemaphoreSlim(1, 1))
            {
                fixture.Assets[Image] = "photo"; fixture.Assets[Other] = "video"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true);
                var scheduled = new ConversionApproval(true, _ => throw new InvalidOperationException("No scheduled prompt."));
                var preview = await fixture.Preview();
                var first = await fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, null, Token,
                    (_, __, ___, token) => scheduled.DecideAsync(true, token));
                Assert.Equal(1, first.Skipped);
                Assert.True(File.Exists(fixture.ImagePath(Image)));
                Assert.False(File.Exists(fixture.VideoPath(Other)));
                Assert.Empty(await fixture.Managed.GetPendingVideoConversionsAsync(Token));

                var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure"),
                    status => { if (status.State == "AwaitingApproval") waiting.TrySetResult(true); }))
                {
                    jobs.Start("Export", () => "", async (_, token) =>
                    {
                        var approval = new ConversionApproval(false, jobs.WaitForConversionApprovalAsync);
                        var next = await fixture.Preview();
                        await fixture.Managed.ApplyAsync(new[] { Album }, true, true, next.Snapshot, false, null, token,
                            (_, __, ___, cancellation) => approval.DecideAsync(true, cancellation));
                    });
                    await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(File.Exists(fixture.VideoPath(Other)));
                    jobs.DecideConversions(jobs.Read().ConversionReviewId, true);
                    await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal("Completed", jobs.Read().State);
                }
                Assert.Equal("video", File.ReadAllText(fixture.VideoPath(Other)));
                Assert.Single(await fixture.Managed.GetPendingVideoConversionsAsync(Token));
                await VideoConversionBatch.RunAsync(fixture.Managed, WriteConverted, _ => Task.CompletedTask, _ => { }, Token);
                Assert.False(File.Exists(fixture.VideoPath(Other)));
                Assert.Equal("converted", File.ReadAllText(Path.ChangeExtension(fixture.VideoPath(Other), ".mp4")));
                Assert.False(await fixture.Managed.HasPendingVideoConversionWorkAsync(Token));
            }
        }

        [RequiresFfmpegFact]
        public async Task ApprovedImportConvertsAndReplacesTheExportWithRealFfmpeg()
        {
            var ffmpeg = Environment.GetEnvironmentVariable("EMBY_IMMICH_TEST_FFMPEG");
            var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg), "ffprobe.exe");
            using (var fixture = new Fixture { IncludeChecksum = true, VideoExtension = ".mov" })
            {
                var source = Path.Combine(fixture.Root, "source.mov");
                Assert.Equal(0, await VideoNormalizer.RunEncoderAsync(ffmpeg, null, new[]
                {
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-n",
                    "-f", "lavfi", "-i", "testsrc2=size=128x72:rate=10",
                    "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=44100", "-t", "3",
                    "-c:v", "mpeg4", "-c:a", "aac", source
                }, Token));
                fixture.Assets[Other] = "source-version"; fixture.Videos.Add(Other);
                fixture.BinaryAssets[Other] = File.ReadAllBytes(source);
                var originalBytes = (byte[])fixture.BinaryAssets[Other].Clone();
                File.Delete(source);
                fixture.Managed.Initialize(true);
                var normalizer = new VideoNormalizer((path, token) => VideoNormalizationTests.ProbeWithFfprobeAsync(ffprobe, path, token),
                    (arguments, token) => VideoNormalizer.RunEncoderAsync(ffmpeg, null, arguments, token));
                var preview = await fixture.Preview();
                await fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, null, Token,
                    async (_, __, path, token) =>
                    {
                        Assert.True(await normalizer.RequiresConversionAsync(path, token));
                        return ManagedExport.VideoImportDecision.QueueConversion;
                    });
                Assert.True(File.Exists(fixture.VideoPath(Other)));
                await VideoConversionBatch.RunAsync(fixture.Managed, async (input, output, report, token) =>
                {
                    await normalizer.NormalizeAsync(input, output, report, token);
                }, _ => Task.CompletedTask, _ => { }, Token);
                Assert.False(File.Exists(fixture.VideoPath(Other)));
                var converted = Path.ChangeExtension(fixture.VideoPath(Other), ".mp4");
                var media = await VideoNormalizationTests.ProbeWithFfprobeAsync(ffprobe, converted, Token);
                Assert.Contains(media.MediaStreams, stream => stream.Type == MediaBrowser.Model.Entities.MediaStreamType.Video && stream.Codec == "h264");
                Assert.Contains(media.MediaStreams, stream => stream.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio && stream.Codec == "aac");
                Assert.Equal(1, (await fixture.Apply()).Unchanged);
                Assert.Equal(originalBytes, fixture.BinaryAssets[Other]);
                Assert.False(await fixture.Managed.HasPendingVideoConversionWorkAsync(Token));
            }
        }

        [Fact]
        public async Task InterruptedApprovedImportCommitsVersionBoundQueueFlagWithPublication()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var manifest = fixture.ReadManifest(); var record = manifest.Files.Single();
                record.Pending = "replace"; record.NextHash = Hash("new"); record.TempId = Guid.NewGuid().ToString("N");
                record.NextRemoteVersion = "new remote version"; record.NextConversionRequested = true;
                File.WriteAllText(fixture.VideoPath(Other), "new"); fixture.WriteManifest(manifest);
                var pending = Assert.Single(await fixture.Managed.GetPendingVideoConversionsAsync(Token));
                Assert.Equal(Hash("new"), pending.Hash); Assert.Equal("new remote version", pending.RemoteVersion);
                Assert.Null(fixture.ReadManifest().Files.Single().Pending);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CancelledOrTamperedImportDecisionDoesNotPublishOrQueueVideo(bool cancel)
        {
            using (var fixture = new Fixture())
            using (var cancellation = new CancellationTokenSource())
            {
                fixture.Assets[Other] = "video"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); var preview = await fixture.Preview();
                var operation = fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, null, cancellation.Token,
                    (album, asset, temporary, token) =>
                    {
                        if (cancel) cancellation.Cancel();
                        else File.WriteAllText(temporary, "tampered");
                        return Task.FromResult(ManagedExport.VideoImportDecision.QueueConversion);
                    });
                if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
                else await Assert.ThrowsAsync<IOException>(() => operation);
                Assert.False(File.Exists(fixture.VideoPath(Other)));
                Assert.Empty(await fixture.Managed.GetPendingVideoConversionsAsync(Token));
                Assert.Empty(fixture.ReadManifest().Files);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RefreshMissingConvertedExportNeverLabelsOriginalAsMp4OrOverwritesUnmanagedSource(bool unmanagedSource)
        {
            using (var fixture = new Fixture { VideoExtension = ".mov", IncludeChecksum = true })
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var converted = await fixture.Managed.ConvertManagedVideoAsync(Album, Other, WriteConverted, Token);
                File.Delete(converted);
                if (unmanagedSource) File.WriteAllText(fixture.VideoPath(Other), "user copy");
                var result = await fixture.Apply();
                Assert.Equal(unmanagedSource ? 1 : 0, result.Conflicts);
                Assert.Equal(unmanagedSource ? "user copy" : "original", File.ReadAllText(fixture.VideoPath(Other)));
                Assert.False(File.Exists(converted));
                if (!unmanagedSource) Assert.Equal(".mov", fixture.ReadManifest().Files.Single().Extension);
            }
        }

        [Fact]
        public async Task CancelledDownloadDoesNotReconcileAwayPreviouslyCompletedFiles()
        {
            using (var fixture = new Fixture())
            using (var cancellation = new CancellationTokenSource())
            {
                fixture.Assets[Image] = "completed";
                fixture.Managed.Initialize(true); await fixture.Apply();
                fixture.Assets.Remove(Image); fixture.Assets[Other] = "new original";
                var preview = await fixture.Preview();
                fixture.OnOriginal = id => { if (id == Other) cancellation.Cancel(); };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Managed.ApplyAsync(new[] { Album },
                    true, true, preview.Snapshot, false, Array.Empty<string>(), cancellation.Token));
                Assert.Equal("completed", File.ReadAllText(fixture.ImagePath(Image)));
                Assert.Contains(fixture.ReadManifest().Files, record => record.AssetId == Image);
                Assert.False(File.Exists(fixture.ImagePath(Other)));
            }
        }

        [Fact]
        public async Task UnchangedVersionedOriginalIsRevalidatedLocallyWithoutDownloadingAgain()
        {
            using (var fixture = new Fixture { IncludeChecksum = true })
            {
                fixture.Assets[Image] = "original"; fixture.Managed.Initialize(true);
                var downloads = 0; fixture.OnOriginal = _ => downloads++;
                await fixture.Apply();
                Assert.Equal(1, downloads);
                Assert.Equal(1, (await fixture.Apply()).Unchanged);
                Assert.Equal(1, downloads);
                fixture.Assets[Image] = "changed";
                Assert.Equal(1, (await fixture.Apply()).Updated);
                Assert.Equal(2, downloads);
                File.WriteAllText(fixture.ImagePath(Image), "modified locally");
                Assert.Equal(1, (await fixture.Apply()).Conflicts);
                Assert.Equal(2, downloads);
            }
        }

        [Fact]
        public async Task NormalizedPlaybackIsOwnedReusedAndRemovedWithoutChangingOriginals()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var assets = new[] { new ImmichAsset { Id = Other, Type = "VIDEO", OriginalFileName = "video.mp4" } };
                Assert.True(await fixture.Managed.VerifyRetainedAlbumAsync(Album, assets, false, Token));
                Assert.False(await fixture.Managed.VerifyRetainedAlbumAsync(Album, assets, true, Token));
                var calls = 0;
                Task Normalize(string input, string output, Action<string> report, CancellationToken token)
                { calls++; Assert.Equal("original", File.ReadAllText(input)); File.WriteAllText(output, "playback"); return Task.CompletedTask; }
                await fixture.Managed.NormalizeAlbumAsync(Album, Normalize, Token);
                await fixture.Managed.NormalizeAlbumAsync(Album, Normalize, Token);
                Assert.Equal(1, calls);
                var playback = Assert.Single(ManagedExport.PlaybackSources(fixture.Root, true));
                Assert.Equal("original", File.ReadAllText(playback.Key)); Assert.Equal("playback", File.ReadAllText(playback.Value));
                Assert.DoesNotContain(Path.Combine(fixture.Root, "albums"), playback.Value);
                Assert.Empty(ManagedExport.PlaybackSources(fixture.Root, false));
                Assert.True(await fixture.Managed.VerifyRetainedAlbumAsync(Album, assets, true, Token));
                File.WriteAllText(playback.Value, "local modification");
                Assert.False(await fixture.Managed.VerifyRetainedAlbumAsync(Album, assets, true, Token));
                await Assert.ThrowsAsync<IOException>(() => ManagedExport.CheckAlbumDeletionAsync(fixture.Root, Album, Token));
                await Assert.ThrowsAsync<IOException>(() => fixture.Managed.NormalizeAlbumAsync(Album, Normalize, Token));
                Assert.Equal("original", File.ReadAllText(playback.Key));
                File.WriteAllText(playback.Value, "playback");
                await ManagedExport.DeleteAlbumAsync(fixture.Root, Album, Token);
                Assert.False(File.Exists(playback.Key)); Assert.False(File.Exists(playback.Value));
            }
        }

        [Fact]
        public async Task CancelledNormalizationRetainsOriginalAndCleansOnlyItsTemporaryFile()
        {
            using (var fixture = new Fixture())
            using (var cancellation = new CancellationTokenSource())
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                string temporary = null;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    fixture.Managed.NormalizeAlbumAsync(Album, (input, output, report, token) =>
                    { temporary = output; File.WriteAllText(output, "incomplete"); cancellation.Cancel(); return Task.CompletedTask; }, cancellation.Token));
                Assert.False(File.Exists(temporary));
                Assert.Empty(ManagedExport.PlaybackSources(fixture.Root, true));
                var original = Directory.GetFiles(Path.Combine(fixture.Root, "albums"), "*.mp4", SearchOption.AllDirectories).Single();
                Assert.Equal("original", File.ReadAllText(original));
                Assert.Null(fixture.ReadManifest().Files.Single().PlaybackHash);
            }
        }

        [Fact]
        public async Task InterruptedEncoderTemporaryFileIsRecoveredBeforeRetry()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                var manifest = fixture.ReadManifest(); var record = manifest.Files.Single();
                record.PlaybackTempId = Guid.NewGuid().ToString("N"); record.PlaybackPendingOriginalHash = record.Hash;
                var directory = Path.Combine(fixture.Root, "playback", Album.ToString("D"));
                Directory.CreateDirectory(directory);
                var temporary = Path.Combine(directory, "." + record.PlaybackTempId + ".partial.mp4");
                File.WriteAllText(temporary, "unfinished encoding"); fixture.WriteManifest(manifest);
                await fixture.Managed.NormalizeAlbumAsync(Album, (input, output, report, token) =>
                { File.WriteAllText(output, "playback"); return Task.CompletedTask; }, Token);
                Assert.False(File.Exists(temporary));
                Assert.Null(fixture.ReadManifest().Files.Single().PlaybackTempId);
                Assert.Equal("playback", File.ReadAllText(Assert.Single(ManagedExport.PlaybackSources(fixture.Root, true)).Value));
            }
        }

        [Fact]
        public async Task PlaybackPublicationRecoversAfterAnInterruptedManifestCommit()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Other] = "original"; fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true); await fixture.Apply();
                await fixture.Managed.NormalizeAlbumAsync(Album, (input, output, report, token) =>
                { File.WriteAllText(output, "playback"); return Task.CompletedTask; }, Token);
                var playback = Assert.Single(ManagedExport.PlaybackSources(fixture.Root, true));
                var manifest = fixture.ReadManifest(); var record = manifest.Files.Single();
                File.WriteAllText(playback.Value, "published before interruption");
                using (var sha = SHA256.Create())
                    record.PlaybackPendingHash = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(playback.Value))).Replace("-", "").ToLowerInvariant();
                record.PlaybackPendingOriginalHash = record.Hash; record.PlaybackTempId = Guid.NewGuid().ToString("N");
                fixture.WriteManifest(manifest);
                Assert.True(await fixture.Managed.VerifyRetainedAlbumAsync(Album,
                    new[] { new ImmichAsset { Id = Other, Type = "VIDEO", OriginalFileName = "video.mp4" } }, true, Token));
                Assert.Null(fixture.ReadManifest().Files.Single().PlaybackPendingHash);
                Assert.Equal(record.PlaybackPendingHash, fixture.ReadManifest().Files.Single().PlaybackHash);
            }
        }

        [Fact]
        public async Task ExistingUnmanagedFileDoesNotStopNewFilesOrBecomeOwned()
        {
            var progress = new List<(string Stage, int Total, int Completed, int Conflicts)>();
            using (var fixture = new Fixture(item => progress.Add((item.Stage, item.Total,
                item.Counts == null ? 0 : item.Counts.Added + item.Counts.Updated + item.Counts.Unchanged + item.Counts.Conflicts,
                item.Counts?.Conflicts ?? 0))))
            {
                fixture.Assets[Image] = "one";
                fixture.Assets[Other] = "two";
                var existing = fixture.ImagePath(Image);
                Directory.CreateDirectory(Path.GetDirectoryName(existing));
                File.WriteAllText(existing, "user copy");
                fixture.Managed.Initialize(false);
                var result = await fixture.Apply();
                Assert.Equal(1, result.Added);
                Assert.Equal(1, result.Conflicts);
                Assert.Equal("user copy", File.ReadAllText(existing));
                Assert.Equal("two", File.ReadAllText(fixture.ImagePath(Other)));
                Assert.DoesNotContain(fixture.ReadManifest().Files, x => x.AssetId == Image);
                Assert.Contains(progress, item => item.Stage == "Checking/downloading original" &&
                    item.Completed == 1 && item.Conflicts == 1);
                Assert.Equal(2, progress.Last().Total);
                Assert.Equal(2, progress.Last().Completed);
            }
        }

        [Fact]
        public async Task MissingManifestIsCreatedOnRefreshWithoutAdoptingUnmanagedFiles()
        {
            using var fixture = new Fixture();
            fixture.Assets[Image] = "remote";
            var existing = fixture.ImagePath(Image);
            Directory.CreateDirectory(Path.GetDirectoryName(existing));
            File.WriteAllText(existing, "unmanaged");
            Assert.False(fixture.Managed.IsInitialized);
            fixture.Managed.EnsureInitialized();
            Assert.True(fixture.Managed.IsInitialized);
            var manifest = File.ReadAllText(Path.Combine(fixture.Root, ".embyimmich-manifest.json"));
            fixture.Managed.EnsureInitialized();
            Assert.Equal(manifest, File.ReadAllText(Path.Combine(fixture.Root, ".embyimmich-manifest.json")));
            Assert.Equal(1, (await fixture.Apply()).Conflicts);
            Assert.Empty(fixture.ReadManifest().Files);
            Assert.Equal("unmanaged", File.ReadAllText(existing));
        }

        [Fact]
        public async Task CorruptManifestIsNotRecreated()
        {
            using var fixture = new Fixture();
            var path = Path.Combine(fixture.Root, ".embyimmich-manifest.json");
            File.WriteAllText(path, "corrupt");
            fixture.Managed.EnsureInitialized();
            await Assert.ThrowsAsync<JsonException>(() => fixture.Preview());
            Assert.Equal("corrupt", File.ReadAllText(path));
        }

        [Fact]
        public void DirectoryAtManifestPathIsNotMistakenForMissingFile()
        {
            using var fixture = new Fixture();
            var path = Path.Combine(fixture.Root, ".embyimmich-manifest.json");
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "keep.txt"), "unmanaged");
            Assert.Throws<InvalidDataException>(() => fixture.Managed.EnsureInitialized());
            Assert.Equal("unmanaged", File.ReadAllText(Path.Combine(path, "keep.txt")));
        }

        [WindowsFilesystemFact]
        public async Task UnreadableManifestReportsPermissionsAndIsNotRecreated()
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var fixture = new Fixture();
            fixture.Managed.EnsureInitialized();
            var path = new FileInfo(Path.Combine(fixture.Root, ".embyimmich-manifest.json"));
            var contents = File.ReadAllBytes(path.FullName);
            var denied = path.GetAccessControl();
            using var identity = WindowsIdentity.GetCurrent();
            var rule = new FileSystemAccessRule(identity.User, FileSystemRights.ReadData, AccessControlType.Deny);
            denied.AddAccessRule(rule);
            try
            {
                path.SetAccessControl(denied);
                fixture.Managed.EnsureInitialized();
                var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Preview());
                Assert.Contains("Cannot read", error.Message);
                Assert.Contains("Emby service account", error.Message);
                Assert.IsType<UnauthorizedAccessException>(error.InnerException);
            }
            finally
            {
                denied.RemoveAccessRuleSpecific(rule);
                path.SetAccessControl(denied);
            }
            Assert.Equal(contents, File.ReadAllBytes(path.FullName));
        }

        [WindowsFilesystemFact]
        public void UnwritableDestinationDoesNotPretendManifestWasCreated()
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var fixture = new Fixture();
            var unmanaged = Path.Combine(fixture.Root, "keep.txt");
            File.WriteAllText(unmanaged, "unmanaged");
            var directory = new DirectoryInfo(fixture.Root);
            var denied = directory.GetAccessControl();
            using var identity = WindowsIdentity.GetCurrent();
            var rule = new FileSystemAccessRule(identity.User, FileSystemRights.CreateFiles, AccessControlType.Deny);
            denied.AddAccessRule(rule);
            try
            {
                directory.SetAccessControl(denied);
                var error = Assert.Throws<UnauthorizedAccessException>(() => fixture.Managed.EnsureInitialized());
                Assert.Contains("Cannot create", error.Message);
                Assert.IsType<UnauthorizedAccessException>(error.InnerException);
                Assert.False(File.Exists(Path.Combine(fixture.Root, ".embyimmich-manifest.json")));
            }
            finally
            {
                denied.RemoveAccessRuleSpecific(rule);
                directory.SetAccessControl(denied);
            }
            fixture.Managed.EnsureInitialized();
            Assert.True(fixture.Managed.IsInitialized);
            Assert.Equal("unmanaged", File.ReadAllText(unmanaged));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResetThenRefreshRetainsManifestAndPreservesUnmanagedFiles(bool factoryReset, bool dropContents)
        {
            using var fixture = new Fixture();
            fixture.Assets[Image] = "photo";
            fixture.Managed.EnsureInitialized();
            await fixture.Apply();
            var manifestPath = Path.Combine(fixture.Root, ".embyimmich-manifest.json");
            var originalManifest = File.ReadAllText(manifestPath);
            var unmanaged = Path.Combine(fixture.Root, "keep.txt");
            File.WriteAllText(unmanaged, "unmanaged");
            var folders = new List<VirtualFolderInfo>
            {
                new VirtualFolderInfo { ItemId = "7", Locations = new[] { Path.Combine(fixture.Root, "albums") } }
            };
            var library = Stub<ILibraryManager>.Create((method, args) =>
            {
                if (method.Name == "GetVirtualFolders") return folders;
                if (method.Name == "RemoveVirtualFolder") { folders.Clear(); return null; }
                if (method.Name == "GetItemList") return Array.Empty<MediaBrowser.Controller.Entities.BaseItem>();
                throw new InvalidOperationException(method.Name);
            });
            var libraries = new CreatedLibraries(Path.Combine(fixture.Root, "libraries.json"));
            libraries.Record("Export", folders[0], folders[0].Locations[0]);
            var settings = new SettingsStore(Path.Combine(fixture.Root, "settings.json"));
            var config = new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "secret",
                OutputRoot = fixture.Root, AlbumIds = Album.ToString() };
            settings.Save(config);
            await SetupService.CompleteCleanupAsync(() => libraries.ResetAsync(library, dropContents, Token),
                outcome => { if (!factoryReset) SetupService.ClearLibrarySelections(config); });
            if (factoryReset) settings.Reset();
            Assert.True(File.Exists(manifestPath));
            if (!dropContents) Assert.Equal(originalManifest, File.ReadAllText(manifestPath));
            Assert.Equal(dropContents, fixture.ReadManifest().Files.Count == 0);
            fixture.Managed.EnsureInitialized();
            Assert.Equal(dropContents ? 1 : 0, (await fixture.Apply()).Added);
            Assert.Equal("photo", File.ReadAllText(fixture.ImagePath(Image)));
            Assert.Equal("unmanaged", File.ReadAllText(unmanaged));
        }

        [Fact]
        public async Task FreshExportsKeepPhotoAndVideoTogetherInOneAlbumDirectory()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "photo";
                fixture.Assets[Other] = "video";
                fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true);
                var result = await fixture.Apply();
                Assert.Equal(2, result.Added);
                var directory = Path.GetDirectoryName(fixture.ImagePath(Image));
                Assert.Equal("photo", File.ReadAllText(fixture.ImagePath(Image)));
                Assert.Equal("video", File.ReadAllText(Path.Combine(directory, Other + ".mp4")));
                Assert.False(Directory.Exists(Path.Combine(fixture.Root, "photos")));
                Assert.False(Directory.Exists(Path.Combine(fixture.Root, "videos")));
            }
        }

        [Fact]
        public async Task UnsupportedManifestIsRejectedWithoutChangingFiles()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "photo";
                fixture.Managed.Initialize(true);
                var manifest = fixture.ReadManifest();
                manifest.Version = 1;
                fixture.WriteManifest(manifest);
                var unrelated = Path.Combine(fixture.Root, "keep.jpg");
                File.WriteAllText(unrelated, "keep");
                var savedManifest = File.ReadAllText(Path.Combine(fixture.Root, ".embyimmich-manifest.json"));
                await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Apply());
                Assert.Equal("keep", File.ReadAllText(unrelated));
                Assert.False(File.Exists(fixture.ImagePath(Image)));
                Assert.Equal(savedManifest, File.ReadAllText(Path.Combine(fixture.Root, ".embyimmich-manifest.json")));
            }
        }

        [Fact]
        public async Task UpdatesUnmodifiedManagedFileAndRetainsModifiedFilesWithoutStopping()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Assets[Other] = "two";
                fixture.Managed.Initialize(true);
                Assert.Equal(2, (await fixture.Apply()).Added);
                fixture.Assets[Image] = "new one";
                fixture.Assets[Other] = "new two";
                File.WriteAllText(fixture.ImagePath(Image), "local edit");
                var result = await fixture.Apply();
                Assert.Equal(1, result.Updated);
                Assert.Equal(1, result.Conflicts);
                Assert.Equal("local edit", File.ReadAllText(fixture.ImagePath(Image)));
                Assert.Equal("new two", File.ReadAllText(fixture.ImagePath(Other)));
            }
        }

        [Fact]
        public async Task FailedDownloadDoesNotPublishPartialMediaAndCanBeRetried()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "photo";
                fixture.Managed.Initialize(true);
                fixture.OriginalStatus = HttpStatusCode.Forbidden;
                await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Apply());
                Assert.False(File.Exists(fixture.ImagePath(Image)));
                Assert.Empty(fixture.ReadManifest().Files);
                Assert.Empty(Directory.GetFiles(fixture.Root, "*.partial", SearchOption.AllDirectories));
                fixture.OriginalStatus = HttpStatusCode.OK;
                Assert.Equal(1, (await fixture.Apply()).Added);
            }
        }

        [Fact]
        public async Task DeletionIsOptInAndOnlyRemovesExplicitlyApprovedManagedFiles()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Assets[Other] = "two";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                var unrelated = Path.Combine(fixture.Root, "keep.txt");
                File.WriteAllText(unrelated, "keep");
                fixture.Assets.Clear();
                var preview = await fixture.Preview();
                Assert.Equal(2, preview.Candidates.Count);
                var defaultResult = await fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, null, Token);
                Assert.Equal(0, defaultResult.Removed);
                Assert.True(File.Exists(fixture.ImagePath(Image)));
                preview = await fixture.Preview();
                var candidate = preview.Candidates.Single(x => x.AssetId == Image);
                var result = await fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, true, new[] { candidate.Path }, Token);
                Assert.Equal(1, result.Removed);
                Assert.False(File.Exists(fixture.ImagePath(Image)));
                Assert.True(File.Exists(fixture.ImagePath(Other)));
                Assert.Equal("keep", File.ReadAllText(unrelated));
            }
        }

        [Fact]
        public async Task RetainsPhotoStillAvailableElsewhereAndLocallyModifiedPhoto()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Assets[Other] = "two";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                fixture.Assets.Clear();
                fixture.Accessible.Add(Image);
                File.WriteAllText(fixture.ImagePath(Other), "edited locally");
                var preview = await fixture.Preview();
                Assert.Empty(preview.Candidates);
            }
        }

        [Fact]
        public async Task RefusesStaleReviewAndUnreviewedRemovalPaths()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                fixture.Assets.Clear();
                var preview = await fixture.Preview();
                var path = Assert.Single(preview.Candidates).Path;
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, new[] { path }, Token));
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, true, new[] { "other" }, Token));
                File.WriteAllText(fixture.ImagePath(Image), "changed after review");
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, true, new[] { path }, Token));
                Assert.Equal("changed after review", File.ReadAllText(fixture.ImagePath(Image)));
            }
        }

        [Fact]
        public async Task IncompleteInventoryOrUnavailableAlbumCannotRemoveCopies()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                fixture.Assets.Clear();
                var preview = await fixture.Preview();
                var candidate = Assert.Single(preview.Candidates);
                fixture.BadInventory = true;
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, true, new[] { candidate.Path }, Token));
                Assert.True(File.Exists(fixture.ImagePath(Image)));
            }
        }

        [Fact]
        public async Task RecoversInterruptedReplacementAfterPublication()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                var manifest = fixture.ReadManifest();
                var entry = Assert.Single(manifest.Files);
                entry.Pending = "replace";
                entry.NextHash = Hash("new");
                entry.TempId = Guid.NewGuid().ToString("N");
                File.WriteAllText(fixture.ImagePath(Image), "new");
                fixture.WriteManifest(manifest);
                await fixture.Preview();
                entry = Assert.Single(fixture.ReadManifest().Files);
                Assert.Null(entry.Pending);
                Assert.Equal(Hash("new"), entry.Hash);
                Assert.Equal("new", File.ReadAllText(fixture.ImagePath(Image)));
            }
        }

        [Fact]
        public async Task DoesNotDeleteWhenAvailabilityCheckFails()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                fixture.Assets.Clear();
                fixture.AssetCheckStatus = HttpStatusCode.Forbidden;
                await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Preview());
                Assert.True(File.Exists(fixture.ImagePath(Image)));
            }
        }

        [Fact]
        public async Task RefusesCleanupIfAssetReturnsAfterPreview()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                fixture.Assets.Clear();
                var preview = await fixture.Preview();
                var candidate = Assert.Single(preview.Candidates);
                fixture.Assets[Image] = "one";
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, true, new[] { candidate.Path }, Token));
                Assert.True(File.Exists(fixture.ImagePath(Image)));
            }
        }

        [Fact]
        public async Task RechecksAvailabilityAfterDownloadsBeforeDeleting()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                fixture.Assets.Clear();
                fixture.Assets[Other] = "two";
                var preview = await fixture.Preview();
                var candidate = Assert.Single(preview.Candidates);
                fixture.OnOriginal = id => { if (id == Other) fixture.Accessible.Add(Image); };
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    fixture.Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, true, new[] { candidate.Path }, Token));
                Assert.True(File.Exists(fixture.ImagePath(Image)));
                Assert.True(File.Exists(fixture.ImagePath(Other)));
            }
        }

        [Fact]
        public async Task RetainsCopiesWhenTheirAlbumIsNoLongerAccessible()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                fixture.AlbumUnavailable = true;
                var preview = await fixture.Managed.PreviewAsync(Array.Empty<Guid>(), true, true, Token);
                Assert.Empty(preview.Candidates);
                Assert.Equal(1, preview.Retained);
                Assert.True(File.Exists(fixture.ImagePath(Image)));
            }
        }

        [Fact]
        public async Task RejectsReviewAfterSelectionOrMediaSettingsChange()
        {
            using (var fixture = new Fixture())
            {
                fixture.Managed.Initialize(true);
                var preview = await fixture.Preview();
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    fixture.Managed.ApplyAsync(Array.Empty<Guid>(), true, true, preview.Snapshot, false, null, Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    fixture.Managed.ApplyAsync(new[] { Album }, false, true, preview.Snapshot, false, null, Token));
            }
        }

        [Fact]
        public async Task RejectsReviewAfterApiKeyChanges()
        {
            using (var fixture = new Fixture())
            {
                fixture.Managed.Initialize(true);
                var preview = await fixture.Preview();
                fixture.ExpectedKey = "other key";
                using (var client = new ImmichClient(new Uri("https://immich.example"), fixture.ExpectedKey, false, new Handler(fixture)))
                {
                    var managed = new ManagedExport(client, fixture.Root);
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, null, Token));
                }
            }
        }

        [Fact]
        public async Task RecoversInterruptedCreateWithoutAdoptingUnpublishedTemporaryFile()
        {
            using (var fixture = new Fixture())
            {
                fixture.Managed.Initialize(true);
                var tempId = Guid.NewGuid().ToString("N");
                var output = fixture.ImagePath(Image);
                var directory = Path.GetDirectoryName(output);
                Directory.CreateDirectory(directory);
                var temporary = Path.Combine(directory, "." + tempId + ".partial");
                File.WriteAllText(temporary, "pending");
                var manifest = fixture.ReadManifest();
                manifest.Files.Add(new ManagedExport.ManagedFile
                {
                    AlbumId = Album, AlbumName = "Private", AssetId = Image, Type = "IMAGE",
                    Extension = ".jpg", Hash = Hash("pending"), Pending = "create", TempId = tempId
                });
                fixture.WriteManifest(manifest);
                await fixture.Preview();
                Assert.False(File.Exists(output));
                Assert.False(File.Exists(temporary));
                Assert.Empty(fixture.ReadManifest().Files);
                fixture.Assets[Image] = "original";
                Assert.Equal(1, (await fixture.Apply()).Added);
            }
        }

        [Fact]
        public async Task NeverOffersVideosForPhotoDeletion()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "one";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                var manifest = fixture.ReadManifest();
                var entry = Assert.Single(manifest.Files);
                entry.Type = "VIDEO";
                entry.Extension = ".mp4";
                var video = Path.Combine(fixture.Root, "albums", "Private - " + Album, Image + ".mp4");
                Directory.CreateDirectory(Path.GetDirectoryName(video));
                File.Move(fixture.ImagePath(Image), video);
                fixture.WriteManifest(manifest);
                fixture.Assets.Clear();
                var preview = await fixture.Preview();
                Assert.Empty(preview.Candidates);
                Assert.True(File.Exists(video));
            }
        }

        [Fact]
        public async Task RejectsManifestFromAnotherServer()
        {
            using (var fixture = new Fixture())
            {
                fixture.Managed.Initialize(true);
                var manifest = fixture.ReadManifest();
                manifest.Server = "https://other.example/api/";
                fixture.WriteManifest(manifest);
                await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Preview());
            }
        }

        private static string Hash(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }

        [Fact]
        public async Task FactoryDropRemovesManagedPhotoAndVideoCopiesButNeverUnmanagedFiles()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "photo";
                fixture.Assets[Other] = "video";
                fixture.Videos.Add(Other);
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                var directory = Path.GetDirectoryName(fixture.ImagePath(Image));
                var unrelated = Path.Combine(directory, "user-copy.jpg");
                File.WriteAllText(unrelated, "keep");
                fixture.ExpectedKey = "no-network-requests-allowed-during-reset";
                var deleted = await ManagedExport.DropResetContentsAsync(fixture.Root, Token);
                Assert.Equal(2, deleted);
                Assert.False(File.Exists(fixture.ImagePath(Image)));
                Assert.False(File.Exists(Path.Combine(directory, Other + ".mp4")));
                Assert.Equal("keep", File.ReadAllText(unrelated));
                Assert.Empty(fixture.ReadManifest().Files);
            }
        }

        [Fact]
        public async Task ModifiedExportBlocksFactoryDropBeforeDeletingAnyOtherCopy()
        {
            using (var fixture = new Fixture())
            {
                fixture.Assets[Image] = "photo";
                fixture.Assets[Other] = "other";
                fixture.Managed.Initialize(true);
                await fixture.Apply();
                File.WriteAllText(fixture.ImagePath(Other), "edited");
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ManagedExport.DropResetContentsAsync(fixture.Root, Token));
                Assert.Equal("photo", File.ReadAllText(fixture.ImagePath(Image)));
                Assert.Equal("edited", File.ReadAllText(fixture.ImagePath(Other)));
                Assert.Equal(2, fixture.ReadManifest().Files.Count);
            }
        }

        private sealed class Fixture : IDisposable
        {
            public string Root { get; } = Path.Combine(Directory.GetCurrentDirectory(), ".embyimmich-managed-" + Guid.NewGuid().ToString("N"));
            public Dictionary<Guid, string> Assets { get; } = new Dictionary<Guid, string>();
            public Dictionary<Guid, byte[]> BinaryAssets { get; } = new Dictionary<Guid, byte[]>();
            public HashSet<Guid> Accessible { get; } = new HashSet<Guid>();
            public HashSet<Guid> Videos { get; } = new HashSet<Guid>();
            public string VideoExtension { get; set; } = ".mp4";
            public bool BadInventory { get; set; }
            public bool AlbumUnavailable { get; set; }
            public Action<Guid> OnOriginal { get; set; }
            public string ExpectedKey { get; set; } = "secret";
            public HttpStatusCode AssetCheckStatus { get; set; } = HttpStatusCode.BadRequest;
            public HttpStatusCode OriginalStatus { get; set; } = HttpStatusCode.OK;
            public ImmichClient Client { get; }
            public ManagedExport Managed { get; }
            public Fixture(Action<ExportProgress> progress = null)
            {
                Directory.CreateDirectory(Root);
                Client = new ImmichClient(new Uri("https://immich.example"), "secret", false, new Handler(this));
                Managed = new ManagedExport(Client, Root, progress);
            }
            public string ImagePath(Guid id) => Path.Combine(Root, "albums", "Private - " + Album, id + ".jpg");
            public string VideoPath(Guid id) => Path.Combine(Root, "albums", "Private - " + Album, id + VideoExtension);
            public bool IncludeChecksum { get; set; }
            public Task<ManagedPreview> Preview() => Managed.PreviewAsync(new[] { Album }, true, true, Token);
            public async Task<ManagedResult> Apply()
            {
                var preview = await Preview();
                return await Managed.ApplyAsync(new[] { Album }, true, true, preview.Snapshot, false, null, Token);
            }
            public ManagedExport.Manifest ReadManifest() =>
                JsonSerializer.Deserialize<ManagedExport.Manifest>(File.ReadAllText(Path.Combine(Root, ".embyimmich-manifest.json")));
            public void WriteManifest(ManagedExport.Manifest manifest) =>
                File.WriteAllText(Path.Combine(Root, ".embyimmich-manifest.json"), JsonSerializer.Serialize(manifest));
            public void Dispose() { Client.Dispose(); Directory.Delete(Root, true); }
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Fixture fixture;
            public Handler(Fixture fixture) => this.fixture = fixture;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(fixture.ExpectedKey, Assert.Single(request.Headers.GetValues("x-api-key")));
                var path = request.RequestUri.AbsolutePath;
                if (path == "/api/albums")
                    return Task.FromResult(Json(fixture.AlbumUnavailable ? "[]" :
                        "[{\"id\":\"" + Album + "\",\"albumName\":\"Private\",\"assetCount\":" + fixture.Assets.Count + "}]"));
                if (path == "/api/albums/" + Album)
                {
                    var entries = fixture.Assets.Select(x => "{\"id\":\"" + x.Key + "\",\"type\":\"" +
                        (fixture.Videos.Contains(x.Key) ? "VIDEO" : "IMAGE") + "\",\"originalFileName\":\"" +
                        (fixture.Videos.Contains(x.Key) ? "video" + fixture.VideoExtension : "image.jpg") + "\"" +
                        (fixture.IncludeChecksum ? ",\"checksum\":" + JsonSerializer.Serialize(x.Value) : "") + "}");
                    var count = fixture.Assets.Count + (fixture.BadInventory ? 1 : 0);
                    return Task.FromResult(Json("{\"id\":\"" + Album + "\",\"assetCount\":" + count + ",\"assets\":[" + string.Join(",", entries) + "]}"));
                }
                if (path.EndsWith("/original"))
                {
                    var id = Guid.Parse(path.Split('/')[3]);
                    fixture.OnOriginal?.Invoke(id);
                    HttpContent content = fixture.BinaryAssets.TryGetValue(id, out var bytes) ?
                        (HttpContent)new ByteArrayContent(bytes) : new StringContent(fixture.Assets[id]);
                    return Task.FromResult(new HttpResponseMessage(fixture.OriginalStatus) { Content = content });
                }

                var assetId = Guid.Parse(path.Split('/')[3]);
                return Task.FromResult(new HttpResponseMessage(fixture.Accessible.Contains(assetId) ? HttpStatusCode.OK : fixture.AssetCheckStatus));
            }
            private static HttpResponseMessage Json(string content) => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }

        private sealed class RequiresFfmpegFactAttribute : FactAttribute
        {
            public RequiresFfmpegFactAttribute()
            {
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EMBY_IMMICH_TEST_FFMPEG")))
                    Skip = "Set EMBY_IMMICH_TEST_FFMPEG to run the portable ffmpeg smoke tests.";
            }

        }

        private sealed class WindowsFilesystemFactAttribute : FactAttribute
        {
            public WindowsFilesystemFactAttribute()
            {
                if (!OperatingSystem.IsWindows()) Skip = "Requires Windows filesystem access-control support.";
            }
        }
    }
}
