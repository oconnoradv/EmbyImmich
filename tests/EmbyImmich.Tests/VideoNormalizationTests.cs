using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class VideoNormalizationTests
    {
        private static MediaSourceInfo Source(string codec = "h264", string audio = "aac", string container = "mp4",
            int width = 1280, int height = 720, int seconds = 30)
        {
            var streams = new List<MediaStream>
            {
                new MediaStream { Type = MediaStreamType.Video, Codec = codec, Width = width, Height = height, Index = 0 }
            };
            if (audio != null) streams.Add(new MediaStream { Type = MediaStreamType.Audio, Codec = audio, Index = 1 });
            return new MediaSourceInfo { Container = container, RunTimeTicks = TimeSpan.FromSeconds(seconds).Ticks, MediaStreams = streams };
        }

        [Fact]
        public async Task ServerConstructorUsesSupportedFfmpegManagerRatherThanObsoleteEncoderGetters()
        {
            var reads = 0;
            var config = Stub<IFfmpegConfiguration>.Create((method, _) =>
                method.Name == "get_EncoderPath" ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "-missing-ffmpeg") :
                method.Name == "get_EnvironmentVariables" ? null :
                throw new InvalidOperationException(method.Name));
            var manager = Stub<IFfmpegManager>.Create((method, _) =>
            {
                Assert.Equal("get_FfmpegConfiguration", method.Name); reads++; return config;
            });
            var media = Stub<IMediaSourceManager>.Create((method, arguments) =>
            {
                Assert.Equal("AddMediaInfoWithProbe", method.Name);
                var source = (MediaSourceInfo)arguments[0]; var input = Source();
                source.Container = input.Container; source.RunTimeTicks = input.RunTimeTicks; source.MediaStreams = input.MediaStreams;
                return Task.CompletedTask;
            });
            var normalizer = new VideoNormalizer(manager, media);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                normalizer.NormalizeAsync("original", Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4"), null, CancellationToken.None));
            Assert.Equal("Unable to start Emby's ffmpeg executable.", error.Message);
            Assert.Equal(1, reads);
        }

        private static void WriteMp4(string path, bool fast = true)
        {
            var ftyp = new byte[] { 0, 0, 0, 8, 102, 116, 121, 112 };
            var moov = new byte[] { 0, 0, 0, 8, 109, 111, 111, 118 };
            var mdat = new byte[] { 0, 0, 0, 9, 109, 100, 97, 116, 1 };
            File.WriteAllBytes(path, ftyp.Concat(fast ? moov : mdat).Concat(fast ? mdat : moov).ToArray());
        }

        [Theory]
        [InlineData("h264", "aac", true)]
        [InlineData("h264", null, true)]
        [InlineData("hevc", "aac", false)]
        [InlineData("h264", "opus", false)]
        public async Task ChoosesCompatibleRemuxOrSoftwareConversion(string codec, string audio, bool copy)
        {
            var path = Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                var input = Source(codec, audio);
                var output = Source(audio: audio == null ? null : "aac");
                var reports = new List<string>();
                IReadOnlyList<string> used = null;
                var normalizer = new VideoNormalizer((p, _) => Task.FromResult(p == path ? output : input),
                    (args, _) => { used = args; WriteMp4(path); return Task.FromResult(0); });
                var result = await normalizer.NormalizeAsync("original", path, reports.Add, CancellationToken.None);
                Assert.Contains(copy ? "remuxed" : "converted", result.Summary);
                Assert.Contains(copy ? "Remuxing" : "Converting", Assert.Single(reports));
                Assert.Equal(copy ? "copy" : "libx264", used[used.ToList().IndexOf("-c:v") + 1]);
                Assert.Contains("+faststart", used);
                if (!copy) { Assert.Contains("yuv420p", used); Assert.Contains("2", used); Assert.Contains("192k", used); }
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public async Task PrefersAacWhenAnotherAudioTrackCannotBeDecoded()
        {
            var path = Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                var input = Source(audio: "none");
                input.MediaStreams.Insert(1, new MediaStream { Type = MediaStreamType.Audio, Codec = "aac", Index = 2 });
                IReadOnlyList<string> used = null;
                var normalizer = new VideoNormalizer((p, _) => Task.FromResult(p == path ? Source() : input),
                    (args, _) => { used = args; WriteMp4(path); return Task.FromResult(0); });
                await normalizer.NormalizeAsync("original", path, null, CancellationToken.None);
                Assert.Contains("0:2", used);
                Assert.DoesNotContain("0:1", used);
                Assert.Equal("copy", used[used.ToList().IndexOf("-c:v") + 1]);
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public async Task RejectsAudioTracksWithoutAnIdentifiedCodec()
        {
            var input = Source(audio: "none");
            var normalizer = new VideoNormalizer((_, __) => Task.FromResult(input),
                (_, __) => throw new InvalidOperationException("The encoder must not run."));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                normalizer.NormalizeAsync("original", Path.Combine(Environment.CurrentDirectory, Guid.NewGuid() + ".mp4"),
                    null, CancellationToken.None));
            Assert.Contains("audio track", error.Message);
        }

        [Fact]
        public async Task RejectsAmbiguousAudioStreamIndex()
        {
            var input = Source();
            input.MediaStreams[1].Index = input.MediaStreams[0].Index;
            var normalizer = new VideoNormalizer((_, __) => Task.FromResult(input),
                (_, __) => throw new InvalidOperationException("The encoder must not run."));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                normalizer.NormalizeAsync("original", Path.Combine(Environment.CurrentDirectory, Guid.NewGuid() + ".mp4"),
                    null, CancellationToken.None));
        }

        [Theory]
        [InlineData("h264", "aac", "mp4", true, false)]
        [InlineData("h264", "aac", "mp4", false, true)]
        [InlineData("hevc", "aac", "mp4", true, true)]
        [InlineData("h264", "opus", "mp4", true, true)]
        [InlineData("h264", "aac", "matroska", true, true)]
        public async Task DetectsVideosRequiringConversionOrRemux(string video, string audio, string container,
            bool fastStart, bool required)
        {
            var path = Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                WriteMp4(path, fastStart);
                var normalizer = new VideoNormalizer((_, __) => Task.FromResult(Source(video, audio, container)),
                    (_, __) => throw new InvalidOperationException("The encoder must not run."));
                Assert.Equal(required, await normalizer.RequiresConversionAsync(path, CancellationToken.None));
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public async Task MultipleAudioTracksRequireReviewEvenWhenAacIsAvailable()
        {
            var input = Source();
            input.MediaStreams.Add(new MediaStream { Type = MediaStreamType.Audio, Codec = "none", Index = 2 });
            var normalizer = new VideoNormalizer((_, __) => Task.FromResult(input),
                (_, __) => throw new InvalidOperationException("The encoder must not run."));
            Assert.True(await normalizer.RequiresConversionAsync("original", CancellationToken.None));
        }

        [Theory]
        [InlineData("container")]
        [InlineData("codec")]
        [InlineData("duration")]
        [InlineData("dimensions")]
        [InlineData("audio")]
        [InlineData("faststart")]
        [InlineData("failed")]
        public async Task RejectsInvalidOutputOrEncoderFailure(string failure)
        {
            var path = Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                var input = Source();
                var output = Source(codec: failure == "codec" ? "hevc" : "h264",
                    audio: failure == "audio" ? null : "aac",
                    container: failure == "container" ? "matroska" : "mp4",
                    width: failure == "dimensions" ? 0 : 1280,
                    seconds: failure == "duration" ? 10 : 30);
                var normalizer = new VideoNormalizer((p, _) => Task.FromResult(p == path ? output : input),
                    (_, __) => { WriteMp4(path, failure != "faststart"); return Task.FromResult(failure == "failed" ? 1 : 0); });
                var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    normalizer.NormalizeAsync("original", path, null, CancellationToken.None));
                Assert.DoesNotContain(path, error.Message);
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public async Task RejectsMissingInputProbeAndExistingOrOriginalOutput()
        {
            var normalizer = new VideoNormalizer((_, __) => Task.FromResult(new MediaSourceInfo()),
                (_, __) => throw new Exception("must not run"));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                normalizer.NormalizeAsync("original", "output.mp4", null, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                normalizer.NormalizeAsync("original.mp4", "original.mp4", null, CancellationToken.None));
            var existing = Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                File.WriteAllText(existing, "original content");
                await Assert.ThrowsAsync<IOException>(() =>
                    normalizer.NormalizeAsync("original", existing, null, CancellationToken.None));
                Assert.Equal("original content", File.ReadAllText(existing));
            }
            finally { if (File.Exists(existing)) File.Delete(existing); }
        }

        [Fact]
        public async Task CancellationIsPassedToProbeAndEncoder()
        {
            using (var cancellation = new CancellationTokenSource())
            {
                var normalizer = new VideoNormalizer((_, token) => Task.FromResult(Source()),
                    async (_, token) => { cancellation.Cancel(); await Task.Delay(Timeout.Infinite, token); return 0; });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    normalizer.NormalizeAsync("original", "output.mp4", null, cancellation.Token));
            }
        }

        [Fact]
        public void QuotesArgumentsWithoutShellExpansionOrLosingBackslashes()
        {
            Assert.Equal("\"a b\"", VideoNormalizer.QuoteArgument("a b"));
            Assert.Equal("\"a\\\"b\"", VideoNormalizer.QuoteArgument("a\"b"));
            Assert.Equal("\"a\\\\\"", VideoNormalizer.QuoteArgument("a\\"));
            Assert.Equal("\"$HOME; & thing\"", VideoNormalizer.QuoteArgument("$HOME; & thing"));
            Assert.Throws<ArgumentException>(() => VideoNormalizer.QuoteArgument("bad\0path"));
        }

        [Fact]
        public async Task RunnerPreservesArgumentsAndConfiguredEnvironment()
        {
            if (!OperatingSystem.IsWindows()) return;
            var directory = Path.Combine(Environment.CurrentDirectory, "arguments & " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var script = Path.Combine(directory, "read arguments.ps1");
                var result = Path.Combine(directory, "result.json");
                File.WriteAllText(script, "param($result,$first,$second,$third)\n" +
                    "[IO.File]::WriteAllText($result, (ConvertTo-Json -Compress @($first,$second,$third,$env:EMBY_NORMALIZER_TEST)))");
                var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe");
                var args = new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                    result, "quotes \"inside\"", "backslash\\", "literal & $x" };
                Assert.Equal(0, await VideoNormalizer.RunEncoderAsync(executable,
                    new[] { new KeyValuePair<string, string>("EMBY_NORMALIZER_TEST", "configured") },
                    args, CancellationToken.None));
                using (var json = JsonDocument.Parse(File.ReadAllText(result)))
                    Assert.Equal(new[] { "quotes \"inside\"", "backslash\\", "literal & $x", "configured" },
                        json.RootElement.EnumerateArray().Select(value => value.GetString()).ToArray());
            }
            finally { Directory.Delete(directory, true); }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CancellationOrTimeoutStopsAndWaitsForTheChild(bool cancel)
        {
            if (!OperatingSystem.IsWindows()) return;
            var marker = Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N") + ".pid");
            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
                    Arguments = "-NoProfile -Command " + VideoNormalizer.QuoteArgument("$PID | Set-Content -LiteralPath '" + marker.Replace("'", "''") + "'; Start-Sleep -Seconds 30"),
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
                };
                using (var cancellation = new CancellationTokenSource())
                {
                    var execution = VideoNormalizer.ExecuteAsync(start, TimeSpan.FromSeconds(cancel ? 60 : 4), cancellation.Token);
                    try
                    {
                        var pid = 0;
                        for (var i = 0; i < 60 && pid == 0; i++)
                        {
                            await Task.Delay(50);
                            try { if (File.Exists(marker)) int.TryParse(File.ReadAllText(marker).Trim(), out pid); }
                            catch (IOException) { }
                        }
                        Assert.True(pid > 0, "Child did not start.");
                        if (cancel)
                        {
                            cancellation.Cancel();
                            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
                        }
                        else await Assert.ThrowsAsync<TimeoutException>(() => execution);
                        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
                    }
                    finally
                    {
                        cancellation.Cancel();
                        try { await execution; } catch (OperationCanceledException) { } catch (TimeoutException) { }
                    }
                }
            }
            finally { if (File.Exists(marker)) File.Delete(marker); }
        }

        [RequiresFfmpegTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PortableFfmpegSmokeTest(bool compatible)
        {
            var ffmpeg = Environment.GetEnvironmentVariable("EMBY_IMMICH_TEST_FFMPEG");
            var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg), "ffprobe.exe");
            var directory = Path.Combine(Environment.CurrentDirectory, "video smoke & " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var input = Path.Combine(directory, compatible ? "input original.mp4" : "input original.mkv");
                var output = Path.Combine(directory, "output & normalized.mp4");
                var generate = new List<string> { "-nostdin", "-hide_banner", "-loglevel", "error", "-n",
                    "-f", "lavfi", "-i", "testsrc2=size=128x72:rate=10",
                    "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=44100", "-t", "3",
                    "-c:v", compatible ? "libx264" : "mpeg4", "-threads", "2",
                    "-c:a", compatible ? "aac" : "libmp3lame", input };
                Assert.Equal(0, await VideoNormalizer.RunEncoderAsync(ffmpeg, null, generate, CancellationToken.None));
                var reads = 0;
                var config = Stub<IFfmpegConfiguration>.Create((method, _) =>
                    method.Name == "get_EncoderPath" ? ffmpeg :
                    method.Name == "get_EnvironmentVariables" ? null : throw new InvalidOperationException(method.Name));
                var manager = Stub<IFfmpegManager>.Create((method, _) =>
                { Assert.Equal("get_FfmpegConfiguration", method.Name); reads++; return config; });
                async Task Probe(MediaSourceInfo source, CancellationToken token)
                {
                    var info = await ProbeWithFfprobeAsync(ffprobe, source.Path, token);
                    source.Container = info.Container; source.RunTimeTicks = info.RunTimeTicks; source.MediaStreams = info.MediaStreams;
                }
                var media = Stub<IMediaSourceManager>.Create((method, arguments) =>
                {
                    Assert.Equal("AddMediaInfoWithProbe", method.Name);
                    return Probe((MediaSourceInfo)arguments[0], (CancellationToken)arguments[3]);
                });
                var normalizer = new VideoNormalizer(manager, media);
                var result = await normalizer.NormalizeAsync(input, output, null, CancellationToken.None);
                Assert.Contains(compatible ? "remuxed" : "converted", result.Summary);
                Assert.Equal(1, reads);
                VideoNormalizer.VerifyFastStart(output);
                var frame = Path.Combine(directory, "seek frame.raw");
                Assert.Equal(0, await VideoNormalizer.RunEncoderAsync(ffmpeg, null, new[]
                {
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-ss", "1.5", "-i", output,
                    "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", frame
                }, CancellationToken.None));
                Assert.Equal(128 * 72 * 3, new FileInfo(frame).Length);
            }
            finally { Directory.Delete(directory, true); }
        }

        [RequiresFfmpegFact]
        public async Task PortableFfmpegUsesAacInsteadOfAnEarlierAudioTrack()
        {
            var ffmpeg = Environment.GetEnvironmentVariable("EMBY_IMMICH_TEST_FFMPEG");
            var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg), "ffprobe.exe");
            var directory = Path.Combine(Environment.CurrentDirectory, "audio selection " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var input = Path.Combine(directory, "input.mkv");
                var output = Path.Combine(directory, "output.mp4");
                Assert.Equal(0, await VideoNormalizer.RunEncoderAsync(ffmpeg, null, new[]
                {
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-n",
                    "-f", "lavfi", "-i", "testsrc2=size=128x72:rate=10",
                    "-f", "lavfi", "-i", "sine=frequency=500:sample_rate=44100",
                    "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=44100",
                    "-t", "3", "-map", "0:v:0", "-map", "1:a:0", "-map", "2:a:0",
                    "-c:v", "libx264", "-threads", "2", "-c:a:0", "libopus", "-c:a:1", "aac", input
                }, CancellationToken.None));
                var normalizer = new VideoNormalizer((path, token) => ProbeWithFfprobeAsync(ffprobe, path, token),
                    (args, token) => VideoNormalizer.RunEncoderAsync(ffmpeg, null, args, token));
                await normalizer.NormalizeAsync(input, output, null, CancellationToken.None);
                var result = await ProbeWithFfprobeAsync(ffprobe, output, CancellationToken.None);
                Assert.Equal("aac", Assert.Single(result.MediaStreams, stream => stream.Type == MediaStreamType.Audio).Codec);
            }
            finally { Directory.Delete(directory, true); }
        }

        [RequiresFfmpegFact]
        public async Task PortableFfmpegCancellationReapsTheExactChild()
        {
            var ffmpeg = Environment.GetEnvironmentVariable("EMBY_IMMICH_TEST_FFMPEG");
            using (var cancellation = new CancellationTokenSource())
            {
                var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var execution = VideoNormalizer.RunEncoderAsync(ffmpeg, null, new[]
                {
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi",
                    "-i", "testsrc2=size=128x72:rate=10", "-t", "30", "-f", "null", "-"
                }, cancellation.Token, pid => started.TrySetResult(pid));
                try
                {
                    var pid = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    using (var process = Process.GetProcessById(pid))
                    {
                        await Task.Delay(500);
                        Assert.False(process.HasExited);
                        cancellation.Cancel();
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
                        Assert.True(process.HasExited);
                    }

                }
                finally
                {
                    cancellation.Cancel();
                    try { await execution; } catch (OperationCanceledException) { }
                }
            }
        }

        private sealed class RequiresFfmpegFactAttribute : FactAttribute
        {
            public RequiresFfmpegFactAttribute()
            {
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EMBY_IMMICH_TEST_FFMPEG")))
                    Skip = "Set EMBY_IMMICH_TEST_FFMPEG to run the portable ffmpeg smoke tests.";
            }
        }

        private sealed class RequiresFfmpegTheoryAttribute : TheoryAttribute
        {
            public RequiresFfmpegTheoryAttribute()
            {
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EMBY_IMMICH_TEST_FFMPEG")))
                    Skip = "Set EMBY_IMMICH_TEST_FFMPEG to run the portable ffmpeg smoke tests.";
            }
        }

        internal static async Task<MediaSourceInfo> ProbeWithFfprobeAsync(string ffprobe, string path, CancellationToken token)
        {
            var args = new[] { "-v", "error", "-show_entries", "format=duration,format_name:stream=index,codec_name,codec_type,width,height",
                "-of", "json", path };
            using (var process = Process.Start(new ProcessStartInfo
            {
                FileName = ffprobe, Arguments = string.Join(" ", args.Select(VideoNormalizer.QuoteArgument)),
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            }))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                try { await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30)); }
                catch { if (!process.HasExited) process.Kill(); await process.WaitForExitAsync(); throw; }
                var json = await stdout;
                await stderr;
                Assert.Equal(0, process.ExitCode);
                using (var document = JsonDocument.Parse(json))
                {
                    var root = document.RootElement;
                    var format = root.GetProperty("format");
                    var streams = new List<MediaStream>();
                    foreach (var stream in root.GetProperty("streams").EnumerateArray())
                    {
                        var type = stream.GetProperty("codec_type").GetString();
                        if (type != "video" && type != "audio") continue;
                        streams.Add(new MediaStream
                        {
                            Type = type == "video" ? MediaStreamType.Video : MediaStreamType.Audio,
                            Index = stream.GetProperty("index").GetInt32(),
                            Codec = stream.GetProperty("codec_name").GetString(),
                            Width = stream.TryGetProperty("width", out var width) ? width.GetInt32() : (int?)null,
                            Height = stream.TryGetProperty("height", out var height) ? height.GetInt32() : (int?)null
                        });
                    }
                    return new MediaSourceInfo
                    {
                        Container = format.GetProperty("format_name").GetString(),
                        RunTimeTicks = TimeSpan.FromSeconds(double.Parse(format.GetProperty("duration").GetString(), CultureInfo.InvariantCulture)).Ticks,
                        MediaStreams = streams
                    };
                }
            }
        }
    }
}
