using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EmbyImmich
{
    internal sealed class AlbumCheckpoint
    {
        public string Fingerprint { get; set; }
        public string Verification { get; set; }
    }

    internal sealed class CheckpointRun
    {
        public string Binding { get; set; }
        public Dictionary<Guid, AlbumCheckpoint> Albums { get; set; } = new Dictionary<Guid, AlbumCheckpoint>();
    }

    internal sealed class RefreshCheckpoints
    {
        private readonly object sync = new object();
        private readonly string path;
        internal RefreshCheckpoints(string path) { this.path = path; }

        internal CheckpointRun Begin(ImmichConfiguration settings, string operation, long owner)
        {
            lock (sync)
            {
                var all = Read();
                var binding = Binding(settings, operation, owner);
                if (!all.TryGetValue(operation, out var run) || run.Binding != binding)
                {
                    run = new CheckpointRun { Binding = binding };
                    all[operation] = run;
                    Write(all);
                }
                return run;
            }
        }

        internal bool HasPending(ImmichConfiguration settings, string operation, long owner)
        {
            lock (sync) return Read().TryGetValue(operation, out var run) && run.Binding == Binding(settings, operation, owner);
        }

        internal void CompleteAlbum(string operation, CheckpointRun run, Guid id, string fingerprint, string verification = null)
        {
            lock (sync)
            {
                var all = Read();
                if (!all.TryGetValue(operation, out var current) || current.Binding != run.Binding)
                    throw new InvalidOperationException("Refresh checkpoints changed while work was active.");
                current.Albums[id] = new AlbumCheckpoint { Fingerprint = fingerprint, Verification = verification };
                Write(all);
                run.Albums[id] = current.Albums[id];
            }
        }

        internal void Finish(string operation)
        {
            lock (sync) { var all = Read(); all.Remove(operation); Write(all); }
        }

        internal void Reset() { lock (sync) Write(new Dictionary<string, CheckpointRun>()); }

        internal void Clear() { lock (sync) Plugin.DeleteSettingsFile(path); }

        internal static string Inventory(ImmichAlbum album, IReadOnlyCollection<ImmichAsset> assets) => Hash(JsonSerializer.Serialize(new
        {
            album.Id, album.Name, Assets = assets.OrderBy(asset => asset.Id).Select(asset =>
                new { asset.Id, asset.Type, asset.OriginalFileName, asset.Checksum, asset.UpdatedAt })
        }));

        internal static bool HasVersions(IReadOnlyCollection<ImmichAsset> assets) =>
            assets.All(asset => !string.IsNullOrWhiteSpace(asset.Checksum) || !string.IsNullOrWhiteSpace(asset.UpdatedAt));

        private static string Binding(ImmichConfiguration settings, string operation, long owner) => Hash(JsonSerializer.Serialize(new
        {
            operation, owner, settings.ServerUrl, settings.ApiKey, settings.AllowInsecureHttp,
            Selection = operation == "Direct" ? settings.DirectAlbumIds : settings.AlbumIds,
            Output = operation == "Direct" ? settings.EmbyPublicUrl : settings.OutputRoot,
            Photos = operation == "Direct" || settings.ExportPhotos,
            Videos = operation == "Direct" || settings.ExportVideos,
            Normalize = operation != "Direct" && settings.NormalizeExportVideos
        }));

        private static string Hash(string value)
        {
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(value)));
        }

        private Dictionary<string, CheckpointRun> Read()
        {
            if (!File.Exists(path)) return new Dictionary<string, CheckpointRun>();
            ExportPaths.EnsureNoLinks(Path.GetDirectoryName(path));
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > 32 * 1024 * 1024)
                throw new InvalidDataException("Refresh checkpoints must be a regular, bounded file.");
            var all = JsonSerializer.Deserialize<Dictionary<string, CheckpointRun>>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Refresh checkpoints are invalid.");
            if (all.Any(pair => pair.Value == null || pair.Value.Albums == null || string.IsNullOrWhiteSpace(pair.Value.Binding) ||
                pair.Value.Albums.Any(album => album.Key == Guid.Empty || album.Value == null || string.IsNullOrWhiteSpace(album.Value.Fingerprint))))
                throw new InvalidDataException("Refresh checkpoints are invalid.");
            return all;
        }

        private void Write(Dictionary<string, CheckpointRun> all)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            ExportPaths.EnsureNoLinks(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(all));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
