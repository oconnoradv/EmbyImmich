using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace EmbyImmich
{
    internal sealed class NormalizedVideoInfo
    {
        internal NormalizedVideoInfo(string summary) { Summary = summary; }
        public string Summary { get; }
    }

    internal sealed class VideoNormalizer
    {
        private static readonly TimeSpan ProcessTimeout = TimeSpan.FromHours(6);
        private readonly Func<string, CancellationToken, Task<MediaSourceInfo>> probe;
        private readonly Func<IReadOnlyList<string>, CancellationToken, Task<int>> run;

        public VideoNormalizer(IFfmpegManager ffmpeg, IMediaSourceManager media)
        {
            if (ffmpeg == null) throw new ArgumentNullException(nameof(ffmpeg));
            if (media == null) throw new ArgumentNullException(nameof(media));
            probe = async (path, token) =>
            {
                var source = new MediaSourceInfo
                {
                    Id = Guid.NewGuid().ToString("N"), Path = path,
                    Protocol = MediaProtocol.File, IsRemote = false
                };
                await media.AddMediaInfoWithProbe(source, false, false, token).ConfigureAwait(false);
                return source;
            };
            run = (arguments, token) => RunEncoderAsync(ffmpeg, arguments, token);
        }

        internal VideoNormalizer(Func<string, CancellationToken, Task<MediaSourceInfo>> probe,
            Func<IReadOnlyList<string>, CancellationToken, Task<int>> run)
        {
            this.probe = probe ?? throw new ArgumentNullException(nameof(probe));
            this.run = run ?? throw new ArgumentNullException(nameof(run));
        }

        internal async Task<bool> RequiresConversionAsync(string path, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A video path is required.");
            var input = await ProbeAsync(path, token).ConfigureAwait(false);
            var video = input.MediaStreams.First(stream => stream.Type == MediaStreamType.Video);
            var audio = input.MediaStreams.Where(stream => stream.Type == MediaStreamType.Audio).ToList();
            var selectedAudio = SelectAudio(input, audio);
            if (!IsMp4(input.Container) || !IsCodec(video.Codec, "h264") || video.Width > 1920 || video.Height > 1080 ||
                audio.Count > 1 || selectedAudio != null && !IsCodec(selectedAudio.Codec, "aac"))
                return true;
            try { VerifyFastStart(path); return false; }
            catch (InvalidDataException) { return true; }
        }

        internal async Task<NormalizedVideoInfo> NormalizeAsync(string originalPath, string temporaryOutputPath,
            Action<string> report, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(originalPath) || string.IsNullOrWhiteSpace(temporaryOutputPath))
                throw new ArgumentException("Video paths are required.");
            if (string.Equals(Path.GetFullPath(originalPath), Path.GetFullPath(temporaryOutputPath),
                Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("The output must differ from the original.");
            if (!string.Equals(Path.GetExtension(temporaryOutputPath), ".mp4", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The temporary output must be an MP4 file.");
            if (File.Exists(temporaryOutputPath)) throw new IOException("The temporary output already exists.");
            token.ThrowIfCancellationRequested();
            var input = await ProbeAsync(originalPath, token).ConfigureAwait(false);
            var video = input.MediaStreams.First(stream => stream.Type == MediaStreamType.Video);
            var audio = input.MediaStreams.Where(stream => stream.Type == MediaStreamType.Audio).ToList();
            var selectedAudio = SelectAudio(input, audio);
            var copy = IsCodec(video.Codec, "h264") && video.Width <= 1920 && video.Height <= 1080 &&
                (selectedAudio == null || IsCodec(selectedAudio.Codec, "aac"));
            report?.Invoke(copy ? "Remuxing compatible video for fast start." : "Converting video to H.264/AAC for fast start.");
            var args = new List<string> { "-nostdin", "-hide_banner", "-loglevel", "error", "-n", "-i", originalPath,
                "-map", "0:v:0" };
            if (selectedAudio != null)
                args.AddRange(new[] { "-map", "0:" + selectedAudio.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            args.AddRange(new[] { "-map_metadata", "-1", "-sn", "-dn" });
            if (copy)
                args.AddRange(new[] { "-c:v", "copy", "-c:a", "copy" });
            else
                args.AddRange(new[] { "-c:v", "libx264", "-preset", "medium", "-crf", "23", "-maxrate", "8M",
                    "-bufsize", "16M", "-threads", "2", "-pix_fmt", "yuv420p", "-vf",
                    "scale=w='min(1920,iw)':h='min(1080,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2", "-c:a", "aac",
                    "-b:a", "192k" });
            args.AddRange(new[] { "-movflags", "+faststart", "-f", "mp4", temporaryOutputPath });
            var exitCode = await run(args, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (exitCode != 0) throw new InvalidDataException(copy
                ? "Video remux failed; the input may not be compatible with MP4."
                : "Video conversion failed.");
            var output = await ProbeAsync(temporaryOutputPath, token).ConfigureAwait(false);
            var outputVideo = output.MediaStreams.First(stream => stream.Type == MediaStreamType.Video);
            if (!IsMp4(output.Container) || !IsCodec(outputVideo.Codec, "h264") ||
                outputVideo.Width > 1920 || outputVideo.Height > 1080 ||
                output.MediaStreams.Any(stream => stream.Type == MediaStreamType.Audio && !IsCodec(stream.Codec, "aac")) ||
                (audio.Count > 0 && !output.MediaStreams.Any(stream => stream.Type == MediaStreamType.Audio)) ||
                Math.Abs(output.RunTimeTicks.Value - input.RunTimeTicks.Value) >
                    Math.Max(TimeSpan.FromMilliseconds(500).Ticks, input.RunTimeTicks.Value / 20))
                throw new InvalidDataException("The converted video did not pass format or duration verification.");
            try { VerifyFastStart(temporaryOutputPath); }
            catch (IOException) { throw new InvalidDataException("Unable to verify the MP4 fast-start header."); }
            catch (UnauthorizedAccessException) { throw new InvalidDataException("Unable to verify the MP4 fast-start header."); }
            return new NormalizedVideoInfo(copy ? "Fast-start MP4 remuxed." : "Fast-start H.264/AAC MP4 converted.");
        }

        private static MediaStream SelectAudio(MediaSourceInfo input, List<MediaStream> audio)
        {
            var selectedAudio = audio.FirstOrDefault(stream => IsCodec(stream.Codec, "aac")) ??
                audio.FirstOrDefault(stream => !string.IsNullOrWhiteSpace(stream.Codec) && !IsCodec(stream.Codec, "none"));
            if (audio.Count > 0 && selectedAudio == null)
                throw new InvalidDataException("No supported audio track was identified; the original video was retained.");
            if (selectedAudio != null && (selectedAudio.Index < 0 ||
                input.MediaStreams.Count(stream => stream.Index == selectedAudio.Index) != 1))
                throw new InvalidDataException("The selected audio track could not be identified; the original video was retained.");
            return selectedAudio;
        }

        private async Task<MediaSourceInfo> ProbeAsync(string path, CancellationToken token)
        {
            MediaSourceInfo source;
            try { source = await probe(path, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { throw new InvalidDataException("Emby could not probe the video."); }
            token.ThrowIfCancellationRequested();
            var video = source?.MediaStreams?.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
            if (source == null || string.IsNullOrWhiteSpace(source.Container) || !source.RunTimeTicks.HasValue ||
                source.RunTimeTicks.Value <= 0 || video == null ||
                string.IsNullOrWhiteSpace(video.Codec) || !video.Width.HasValue || video.Width <= 0 ||
                !video.Height.HasValue || video.Height <= 0)
                throw new InvalidDataException("Emby could not probe the video format and duration.");
            return source;
        }

        private static bool IsCodec(string actual, string expected) =>
            string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

        private static bool IsMp4(string container) => container.Split(',')
            .Any(value => string.Equals(value.Trim(), "mp4", StringComparison.OrdinalIgnoreCase));

        internal static void VerifyFastStart(string path)
        {
            using (var stream = File.OpenRead(path))
            {
                var header = new byte[16];
                var foundMovie = false;
                while (stream.Position < stream.Length)
                {
                    if (stream.Length - stream.Position < 8 || stream.Read(header, 0, 8) != 8)
                        break;
                    ulong size = ((ulong)header[0] << 24) | ((ulong)header[1] << 16) | ((ulong)header[2] << 8) | header[3];
                    var type = Encoding.ASCII.GetString(header, 4, 4);
                    var headerSize = 8;
                    if (size == 1)
                    {
                        if (stream.Read(header, 8, 8) != 8) break;
                        size = 0;
                        for (var i = 8; i < 16; i++) size = (size << 8) | header[i];
                        headerSize = 16;
                    }
                    else if (size == 0) size = (ulong)(stream.Length - stream.Position + 8);
                    if (size < (ulong)headerSize || size - (ulong)headerSize > (ulong)(stream.Length - stream.Position)) break;
                    if (type == "mdat")
                    {
                        if (foundMovie && size > (ulong)headerSize) return;
                        break;
                    }
                    if (type == "moov") foundMovie = true;
                    stream.Seek((long)(size - (ulong)headerSize), SeekOrigin.Current);
                }
            }
            throw new InvalidDataException("The MP4 is missing a fast-start movie header.");
        }

        internal static string QuoteArgument(string value)
        {
            if (value == null || value.IndexOf('\0') >= 0) throw new ArgumentException("Invalid encoder argument.");
            var result = new StringBuilder("\"");
            var slashes = 0;
            foreach (var character in value)
            {
                if (character == '\\') { slashes++; continue; }
                if (character == '"') result.Append('\\', slashes * 2 + 1);
                else result.Append('\\', slashes);
                result.Append(character);
                slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('"');
            return result.ToString();
        }

        internal static async Task<int> RunEncoderAsync(IFfmpegManager ffmpeg, IReadOnlyList<string> arguments, CancellationToken token)
        {
            var config = ffmpeg.FfmpegConfiguration
                ?? throw new InvalidOperationException("Emby's ffmpeg configuration is unavailable.");
            var environment = config.EnvironmentVariables?.Select(variable =>
                new KeyValuePair<string, string>(variable.VariableName, variable.Value));
            return await RunEncoderAsync(config.EncoderPath, environment, arguments, token).ConfigureAwait(false);
        }

        internal static async Task<int> RunEncoderAsync(string executable, IEnumerable<KeyValuePair<string, string>> environment,
            IReadOnlyList<string> arguments, CancellationToken token, Action<int> started = null)
        {
            if (string.IsNullOrWhiteSpace(executable)) throw new InvalidOperationException("Emby's ffmpeg executable is not configured.");
            var start = new ProcessStartInfo
            {
                FileName = executable, Arguments = string.Join(" ", arguments.Select(QuoteArgument)),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (environment != null)
                foreach (var variable in environment)
                    start.EnvironmentVariables[variable.Key] = variable.Value;
            return await ExecuteAsync(start, ProcessTimeout, token, started).ConfigureAwait(false);
        }

        internal static async Task<int> ExecuteAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken token,
            Action<int> started = null)
        {
            using (var process = new Process { StartInfo = start })
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!process.Start()) throw new InvalidOperationException();
                }
                catch (Exception exception) when (!(exception is OperationCanceledException))
                {
                    throw new InvalidOperationException("Unable to start Emby's ffmpeg executable.");
                }
                var stdout = DrainAsync(process.StandardOutput);
                var stderr = DrainAsync(process.StandardError);
                var exited = Task.Run(() => process.WaitForExit());
                if (started != null)
                {
                    try { started(process.Id); }
                    catch
                    {
                        try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
                        await exited.ConfigureAwait(false);
                        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                        throw;
                    }
                }
                using (var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    var delay = Task.Delay(timeout, delayCancellation.Token);
                    if (await Task.WhenAny(exited, delay).ConfigureAwait(false) != exited)
                    {
                        try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
                        await exited.ConfigureAwait(false);
                        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        throw new TimeoutException("Video conversion timed out.");
                    }
                    delayCancellation.Cancel();
                    await exited.ConfigureAwait(false);
                    await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return process.ExitCode;
                }
            }
        }

        private static async Task DrainAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) != 0) { }
        }
    }
}
