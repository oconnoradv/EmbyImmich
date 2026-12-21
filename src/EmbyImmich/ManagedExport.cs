using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyImmich
{
    internal sealed class ManagedExport
    {
        private const string ManifestName = ".embyimmich-manifest.json";
        private const int MaxManifestBytes = 32 * 1024 * 1024;
        private readonly ImmichClient client;
        private readonly string root;
        private readonly string manifestPath;
        private readonly Action<ExportProgress> progress;
        internal bool IsInitialized
        {
            get
            {
                try
                {
                    var attributes = File.GetAttributes(manifestPath);
                    if ((attributes & FileAttributes.Directory) != 0)
                        throw new InvalidDataException("The managed export manifest path is a directory, not a file. Existing contents were not changed.");
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Managed export paths must not contain symbolic links.");
                    return true;
                }
                catch (FileNotFoundException) { return false; }
                catch (UnauthorizedAccessException error) { throw ManifestAccessError("inspect", error); }
            }
        }

        internal void EnsureInitialized()
        {
            if (!IsInitialized) Initialize(false);
        }

        internal ManagedExport(ImmichClient client, string outputRoot, Action<ExportProgress> progress = null)
            : this(outputRoot)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.progress = progress;
        }

        private ManagedExport(string outputRoot)
        {
            root = ExportPaths.ValidateRoot(outputRoot, false);
            manifestPath = Path.Combine(root, ManifestName);
        }

        internal static void VerifyResetOwnership(string outputRoot, string serverUrl)
        {
            Uri server;
            if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out server))
                throw new InvalidOperationException("Cannot verify the older export library without its saved Immich URL.");
            var identity = new Uri(new Uri(server.AbsoluteUri.TrimEnd('/') + "/"), "api/").AbsoluteUri;
            if (new ManagedExport(outputRoot).ReadManifest().Server != identity)
                throw new InvalidDataException("The older export library's ownership does not match the saved Immich server.");
        }

        internal static async Task CheckResetContentsAsync(string outputRoot, CancellationToken token)
        {
            var managed = new ManagedExport(outputRoot);
            var manifest = managed.ReadManifest();
            await managed.RecoverAsync(manifest, token).ConfigureAwait(false);
            foreach (var record in manifest.Files)
            {
                token.ThrowIfCancellationRequested();
                var path = managed.FullPath(record);
                managed.EnsureRegularFile(path);
                if (File.Exists(path) && await HashFileAsync(path, token).ConfigureAwait(false) != record.Hash)
                    throw new InvalidOperationException("A managed export was modified locally. Reset cannot delete this content; restore or move the modified copy before retrying.");
                await managed.CheckPlaybackAsync(record, token).ConfigureAwait(false);
            }
        }

        internal static IReadOnlyCollection<Guid> ResetAlbumIds(string outputRoot) =>
            new ManagedExport(outputRoot).ReadManifest().Files.Select(record => record.AlbumId).Distinct().ToArray();

        internal static async Task<int> DropResetContentsAsync(string outputRoot, CancellationToken token)
        {
            await CheckResetContentsAsync(outputRoot, token).ConfigureAwait(false);
            var managed = new ManagedExport(outputRoot);
            var manifest = managed.ReadManifest();
            var deleted = 0;
            foreach (var record in manifest.Files.ToArray())
            {
                token.ThrowIfCancellationRequested();
                deleted += await managed.DeletePlaybackAsync(manifest, record, token).ConfigureAwait(false);
                var path = managed.FullPath(record);
                managed.EnsureRegularFile(path);
                if (File.Exists(path))
                {
                    if (await HashFileAsync(path, token).ConfigureAwait(false) != record.Hash)
                        throw new IOException("A managed export changed during reset. Remaining contents and ownership records were retained; retry after resolving the change.");
                    File.Delete(path);
                    deleted++;
                }
                manifest.Files.Remove(record);
                managed.Save(manifest);
                var directory = Path.GetDirectoryName(path);
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            return deleted;
        }

        internal static async Task CheckAlbumDeletionAsync(string outputRoot, Guid albumId, CancellationToken token)
        {
            var managed = new ManagedExport(outputRoot);
            var manifest = managed.ReadManifest();
            await managed.RecoverAsync(manifest, token, albumId).ConfigureAwait(false);
            var records = manifest.Files.Where(file => file.AlbumId == albumId).ToArray();
            var paths = new HashSet<string>(records.Select(managed.FullPath),
                Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var directory in managed.AlbumDirectories(albumId))
            {
                ExportPaths.EnsureNoLinks(directory);
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                    if (!paths.Contains(path) || Directory.Exists(path))
                        throw new InvalidOperationException("The album contains unmanaged content. Move it outside the managed album before deleting.");
            }
            foreach (var record in records)
            {
                token.ThrowIfCancellationRequested();
                var path = managed.FullPath(record);
                managed.EnsureRegularFile(path);
                if (File.Exists(path) && await HashFileAsync(path, token).ConfigureAwait(false) != record.Hash)
                    throw new InvalidOperationException("An album export was modified locally. Restore or move the modified copy before deleting.");
                await managed.CheckPlaybackAsync(record, token).ConfigureAwait(false);
            }
        }

        internal static async Task DeleteAlbumAsync(string outputRoot, Guid albumId, CancellationToken token)
        {
            await CheckAlbumDeletionAsync(outputRoot, albumId, token).ConfigureAwait(false);
            var managed = new ManagedExport(outputRoot);
            var manifest = managed.ReadManifest();
            foreach (var record in manifest.Files.Where(file => file.AlbumId == albumId).ToArray())
            {
                token.ThrowIfCancellationRequested();
                await managed.DeletePlaybackAsync(manifest, record, token).ConfigureAwait(false);
                var path = managed.FullPath(record);
                managed.EnsureRegularFile(path);
                if (File.Exists(path))
                {
                    if (await HashFileAsync(path, token).ConfigureAwait(false) != record.Hash)
                        throw new IOException("An album export changed during deletion. Remaining ownership records were retained.");
                    File.Delete(path);
                }
                manifest.Files.Remove(record);
                managed.Save(manifest);
            }
            foreach (var directory in managed.AlbumDirectories(albumId)) Directory.Delete(directory, false);
        }

        private string[] AlbumDirectories(Guid albumId)
        {
            var albums = Path.Combine(root, "albums");
            ExportPaths.EnsureNoLinks(root);
            if (!Directory.Exists(albums)) return Array.Empty<string>();
            ExportPaths.EnsureNoLinks(albums);
            return Directory.GetDirectories(albums).Where(directory =>
                Path.GetFileName(directory).EndsWith(" - " + albumId.ToString("D"), StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        // The caller must serialize export mutations for this root, including refresh/reset.
        internal async Task MarkVideoConversionPendingAsync(Guid albumId, Guid assetId, CancellationToken token)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token, albumId, assetId).ConfigureAwait(false);
            var record = manifest.Files.SingleOrDefault(file => file.AlbumId == albumId && file.AssetId == assetId);
            if (record == null || record.Type != "VIDEO")
                throw new InvalidOperationException("Only a tracked exported video can be approved for conversion.");
            await VerifyOriginalAsync(record, token).ConfigureAwait(false);
            record.ConversionRequestedHash = record.Hash;
            record.ConversionRequestedRemoteVersion = record.RemoteVersion;
            Save(manifest);
        }

        internal async Task<IReadOnlyList<PendingVideoConversion>> GetPendingVideoConversionsAsync(CancellationToken token)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token).ConfigureAwait(false);
            return manifest.Files.Where(file => file.ConversionRequestedHash != null &&
                file.ConversionRequestedHash == file.Hash && file.ConversionRequestedRemoteVersion == file.RemoteVersion)
                .Select(file => new PendingVideoConversion
                {
                    AlbumId = file.AlbumId, AssetId = file.AssetId, Hash = file.Hash, RemoteVersion = file.RemoteVersion
                }).ToArray();
        }

        internal async Task<bool> HasPendingVideoConversionWorkAsync(CancellationToken token,
            IReadOnlyCollection<Guid> selectedAlbums = null)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token).ConfigureAwait(false);
            return manifest.NeedsConversionScan || manifest.Files.Any(file => file.ConversionRequestedHash != null &&
                (selectedAlbums == null || selectedAlbums.Contains(file.AlbumId)) &&
                file.ConversionRequestedHash == file.Hash && file.ConversionRequestedRemoteVersion == file.RemoteVersion);
        }

        internal async Task<bool> IsConversionScanPendingAsync(CancellationToken token)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token).ConfigureAwait(false);
            return manifest.NeedsConversionScan;
        }

        internal async Task MarkConversionScanCompleteAsync(CancellationToken token)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token).ConfigureAwait(false);
            if (!manifest.NeedsConversionScan) return;
            manifest.NeedsConversionScan = false;
            Save(manifest);
        }

        internal Task<string> ConvertManagedVideoAsync(Guid albumId, Guid assetId,
            Func<string, string, Action<string>, CancellationToken, Task> convert, CancellationToken token) =>
            ConvertManagedVideoAsync(albumId, assetId, convert, token, null);

        // Queue workers use the enumerated approval, not just IDs, to reject stale work.
        internal Task<string> ConvertPendingVideoAsync(PendingVideoConversion approval,
            Func<string, string, Action<string>, CancellationToken, Task> convert, CancellationToken token)
        {
            if (approval == null) throw new ArgumentNullException(nameof(approval));
            return ConvertManagedVideoAsync(approval.AlbumId, approval.AssetId, convert, token, approval);
        }

        private async Task<string> ConvertManagedVideoAsync(Guid albumId, Guid assetId,
            Func<string, string, Action<string>, CancellationToken, Task> convert, CancellationToken token, PendingVideoConversion approval)
        {
            if (convert == null) throw new ArgumentNullException(nameof(convert));
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token, albumId, assetId).ConfigureAwait(false);
            var record = manifest.Files.SingleOrDefault(file => file.AlbumId == albumId && file.AssetId == assetId);
            if (record == null || record.Type != "VIDEO")
                throw new InvalidOperationException("Only a tracked exported video can be converted.");
            if (approval != null && (!IsHash(approval.Hash) || approval.Hash != record.ConversionRequestedHash ||
                approval.RemoteVersion != record.ConversionRequestedRemoteVersion))
                throw new IOException("The queued video approval is stale; no file was converted.");
            if (record.ConversionRequestedHash != null && (record.ConversionRequestedHash != record.Hash ||
                record.ConversionRequestedRemoteVersion != record.RemoteVersion))
                throw new IOException("The approved exported video version changed; approve conversion again.");
            var original = FullPath(record);
            var destination = Path.ChangeExtension(original, ".mp4");
            await VerifyOriginalAsync(record, token).ConfigureAwait(false);
            await CheckPlaybackAsync(record, token).ConfigureAwait(false);
            EnsureRegularFile(destination);
            if (record.Extension != ".mp4" && (File.Exists(destination) || Directory.Exists(destination)))
                throw new IOException("The MP4 destination already exists; conversion will not overwrite it.");
            var temporary = Path.Combine(Path.GetDirectoryName(original), "." + Guid.NewGuid().ToString("N") + ".partial.mp4");
            record.Pending = "convert";
            record.TempId = Path.GetFileName(temporary).Substring(1, 32);
            record.NextExtension = ".mp4";
            Save(manifest);
            try
            {
                await convert(original, temporary, stage => Report(stage, record.AlbumName, assetId + ".mp4"), token).ConfigureAwait(false);
                EnsureRegularFile(temporary);
                using (var file = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (file.Length == 0) throw new InvalidDataException("Video conversion produced an empty file.");
                    file.Flush(true);
                }
                record.NextHash = await HashFileAsync(temporary, token).ConfigureAwait(false);
                Save(manifest);
                await VerifyOriginalAsync(record, token).ConfigureAwait(false);
                await CheckPlaybackAsync(record, token).ConfigureAwait(false);
                EnsureRegularFile(destination);
                token.ThrowIfCancellationRequested();
                if (record.Extension == ".mp4") File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
                // Once published, finish the journal without cancellation so ownership is not lost.
                await RecoverAsync(manifest, CancellationToken.None, albumId, assetId).ConfigureAwait(false);
                return FullPath(record);
            }
            finally
            {
                EnsureRegularFile(temporary);
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private async Task VerifyOriginalAsync(ManagedFile record, CancellationToken token)
        {
            var path = FullPath(record);
            EnsureRegularFile(path);
            if (!File.Exists(path) || await HashFileAsync(path, token).ConfigureAwait(false) != record.Hash)
                throw new IOException("The managed exported video changed or is missing; it was not overwritten.");
        }

        internal async Task NormalizeAlbumAsync(Guid albumId,
            Func<string, string, Action<string>, CancellationToken, Task> normalize, CancellationToken token)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token, albumId).ConfigureAwait(false);
            foreach (var record in manifest.Files.Where(file => file.AlbumId == albumId && file.Type == "VIDEO"))
            {
                token.ThrowIfCancellationRequested();
                var original = FullPath(record);
                EnsureRegularFile(original);
                if (!File.Exists(original) || await HashFileAsync(original, token).ConfigureAwait(false) != record.Hash)
                    throw new IOException("The video original changed before normalization; it was retained.");
                var destination = PlaybackPath(record);
                EnsureRegularFile(destination);
                if (File.Exists(destination))
                {
                    if (string.IsNullOrWhiteSpace(record.PlaybackHash) ||
                        await HashFileAsync(destination, token).ConfigureAwait(false) != record.PlaybackHash)
                        throw new IOException("A playback copy is modified or unmanaged; normalization will not overwrite it.");
                    if (record.PlaybackOriginalHash == record.Hash)
                    {
                        Report("Retained normalized video", record.AlbumName, record.AssetId + ".mp4");
                        continue;
                    }
                }
                var directory = Path.GetDirectoryName(destination);
                Directory.CreateDirectory(directory);
                ExportPaths.EnsureNoLinks(directory);
                var temporaryId = Guid.NewGuid().ToString("N");
                var temporary = Path.Combine(directory, "." + temporaryId + ".partial.mp4");
                record.PlaybackTempId = temporaryId;
                record.PlaybackPendingOriginalHash = record.Hash;
                Save(manifest);
                try
                {
                    await normalize(original, temporary, stage => Report(stage, record.AlbumName, record.AssetId + ".mp4"), token).ConfigureAwait(false);
                    var hash = await HashFileAsync(temporary, token).ConfigureAwait(false);
                    if (new FileInfo(temporary).Length == 0) throw new InvalidDataException("Video normalization produced an empty file.");
                    record.PlaybackPendingHash = hash;
                    record.PlaybackPendingOriginalHash = record.Hash;
                    record.PlaybackTempId = temporaryId;
                    Save(manifest);
                    token.ThrowIfCancellationRequested();
                    if (await HashFileAsync(original, token).ConfigureAwait(false) != record.Hash)
                        throw new IOException("The original changed during normalization; the playback copy was not published.");
                    EnsureRegularFile(destination);
                    if (File.Exists(destination))
                    {
                        if (await HashFileAsync(destination, token).ConfigureAwait(false) != record.PlaybackHash)
                            throw new IOException("The playback copy changed during normalization; it was retained.");
                        File.Replace(temporary, destination, null);
                    }
                    else File.Move(temporary, destination);
                    record.PlaybackHash = hash;
                    record.PlaybackOriginalHash = record.Hash;
                    ClearPlaybackPending(record);
                    Save(manifest);
                }
                finally
                {
                    EnsureRegularFile(temporary);
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
        }

        internal async Task<bool> VerifyRetainedAlbumAsync(Guid id, IReadOnlyCollection<ImmichAsset> assets,
            bool normalized, CancellationToken token)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token, id).ConfigureAwait(false);
            foreach (var asset in assets)
            {
                var record = manifest.Files.SingleOrDefault(file => file.AlbumId == id && file.AssetId == asset.Id);
                if (record == null || record.Type != asset.Type ||
                    (record.SourceExtension ?? record.Extension) != ExportPaths.GetExtension(asset) ||
                    (!string.IsNullOrWhiteSpace(string.IsNullOrWhiteSpace(asset.Checksum) ? asset.UpdatedAt : asset.Checksum) &&
                        record.RemoteVersion != (string.IsNullOrWhiteSpace(asset.Checksum) ? asset.UpdatedAt : asset.Checksum))) return false;
                var path = FullPath(record);
                EnsureRegularFile(path);
                if (!File.Exists(path) || await HashFileAsync(path, token).ConfigureAwait(false) != record.Hash) return false;
                if (normalized && record.Type == "VIDEO" && record.SourceHash == null)
                {
                    var playback = PlaybackPath(record);
                    EnsureRegularFile(playback);
                    if (record.PlaybackOriginalHash != record.Hash || !File.Exists(playback) ||
                        await HashFileAsync(playback, token).ConfigureAwait(false) != record.PlaybackHash) return false;
                }
            }
            return true;
        }

        internal async Task<Dictionary<string, VideoThumbnailSource>> VideoThumbnailSourcesAsync(IReadOnlyCollection<Guid> selected,
            bool normalized, Action<Guid, string> unavailable, CancellationToken token)
        {
            var result = new Dictionary<string, VideoThumbnailSource>(Path.DirectorySeparatorChar == '\\' ?
                StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var manifest = ReadManifest();
            var albums = await client.GetAlbumsAsync(token).ConfigureAwait(false);
            foreach (var id in selected)
            {
                var album = albums.SingleOrDefault(value => value.Id == id)
                    ?? throw new InvalidOperationException("A selected Export album is no longer available.");
                var assets = await client.GetAlbumAssetsAsync(album, token).ConfigureAwait(false);
                foreach (var record in manifest.Files.Where(value => value.AlbumId == id && value.Type == "VIDEO"))
                {
                    token.ThrowIfCancellationRequested();
                    if (!assets.Any(value => value.Id == record.AssetId && value.Type == "VIDEO")) continue;
                    var path = FullPath(record);
                    EnsureRegularFile(path);
                    if (!File.Exists(path) || await HashFileAsync(path, token).ConfigureAwait(false) != record.Hash)
                    {
                        unavailable(record.AssetId, "the managed Export copy is missing or locally modified");
                        continue;
                    }
                    if (normalized && record.PlaybackHash != null && record.PlaybackOriginalHash == record.Hash)
                    {
                        path = PlaybackPath(record);
                        EnsureRegularFile(path);
                        if (!File.Exists(path) || await HashFileAsync(path, token).ConfigureAwait(false) != record.PlaybackHash)
                        {
                            unavailable(record.AssetId, "the managed playback copy is missing or locally modified");
                            continue;
                        }
                    }
                    result.Add(path, new VideoThumbnailSource { AlbumId = id, AssetId = record.AssetId });
                }
            }
            return result;
        }

        internal static Dictionary<string, string> PlaybackSources(string outputRoot, bool enabled)
        {
            var result = new Dictionary<string, string>(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (!enabled || !File.Exists(Path.Combine(outputRoot, ManifestName))) return result;
            var managed = new ManagedExport(outputRoot);
            foreach (var record in managed.ReadManifest().Files.Where(file => file.Type == "VIDEO" &&
                file.PlaybackHash != null && file.PlaybackOriginalHash == file.Hash))
            {
                var playback = managed.PlaybackPath(record);
                managed.EnsureRegularFile(playback);
                if (!File.Exists(playback)) throw new InvalidDataException("A managed video playback copy is missing. Refresh Export Channel to rebuild it.");
                result.Add(managed.FullPath(record), playback);
            }
            return result;
        }

        private string PlaybackPath(ManagedFile record)
        {
            ExportPaths.EnsureNoLinks(root);
            var directory = Path.Combine(root, "playback", record.AlbumId.ToString("D"));
            if (Directory.Exists(directory)) ExportPaths.EnsureNoLinks(directory);
            var identity = HashBytes(Encoding.UTF8.GetBytes(RecordPath(record))).Substring(0, 16);
            return Path.Combine(directory, record.AssetId.ToString("D") + "-" + identity + ".mp4");
        }

        private async Task CheckPlaybackAsync(ManagedFile record, CancellationToken token)
        {
            if (record.Type != "VIDEO") return;
            var path = PlaybackPath(record);
            EnsureRegularFile(path);
            if (File.Exists(path) && (record.PlaybackHash == null ||
                await HashFileAsync(path, token).ConfigureAwait(false) != record.PlaybackHash))
                throw new IOException("A managed playback copy was modified or is untracked; it cannot be deleted.");
        }

        private async Task<int> DeletePlaybackAsync(Manifest manifest, ManagedFile record, CancellationToken token)
        {
            if (record.Type != "VIDEO") return 0;
            await CheckPlaybackAsync(record, token).ConfigureAwait(false);
            var path = PlaybackPath(record);
            var deleted = File.Exists(path) ? 1 : 0;
            if (deleted != 0) File.Delete(path);
            record.PlaybackHash = null; record.PlaybackOriginalHash = null;
            Save(manifest);
            var directory = Path.GetDirectoryName(path);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            return deleted;
        }

        private async Task RecoverPlaybackAsync(Manifest manifest, CancellationToken token, Guid? onlyAlbum, Guid? onlyAsset)
        {
            foreach (var record in manifest.Files.Where(file => file.PlaybackTempId != null &&
                (!onlyAlbum.HasValue || file.AlbumId == onlyAlbum.Value) &&
                (!onlyAsset.HasValue || file.AssetId == onlyAsset.Value)))
            {
                var path = PlaybackPath(record);
                EnsureRegularFile(path);
                var hash = File.Exists(path) ? await HashFileAsync(path, token).ConfigureAwait(false) : null;
                if (record.PlaybackPendingHash != null && hash == record.PlaybackPendingHash)
                {
                    record.PlaybackHash = hash; record.PlaybackOriginalHash = record.PlaybackPendingOriginalHash;
                }
                else if (hash != null && hash != record.PlaybackHash)
                    throw new IOException("Interrupted normalization conflicts with a modified playback copy.");
                var temporary = Path.Combine(Path.GetDirectoryName(path), "." + record.PlaybackTempId + ".partial.mp4");
                EnsureRegularFile(temporary);
                if (File.Exists(temporary))
                {
                    if (record.PlaybackPendingHash != null &&
                        await HashFileAsync(temporary, token).ConfigureAwait(false) != record.PlaybackPendingHash)
                        throw new IOException("An interrupted normalization temporary file was modified.");
                    File.Delete(temporary);
                }
                ClearPlaybackPending(record);
                Save(manifest);
            }
        }

        private static void ClearPlaybackPending(ManagedFile record)
        {
            record.PlaybackPendingHash = null; record.PlaybackPendingOriginalHash = null; record.PlaybackTempId = null;
        }

        internal void Initialize(bool requireEmpty)
        {
            ExportPaths.ValidateRoot(root, requireEmpty);
            var manifest = new Manifest { Version = 2, Root = root, Server = client.ServerIdentity };
            try
            {
                using (var file = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
            }
            catch (UnauthorizedAccessException error) { throw ManifestAccessError("create", error); }
            catch (IOException error) { throw ManifestWriteError("create", error); }
        }

        internal async Task<ManagedPreview> PreviewAsync(IReadOnlyCollection<Guid> selected, bool photos, bool videos, CancellationToken token)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token).ConfigureAwait(false);
            var inventory = await InventoryAsync(manifest, selected, photos, videos, token).ConfigureAwait(false);
            return await PreviewAsync(manifest, inventory, token).ConfigureAwait(false);
        }

        // videoDecision receives album ID, asset ID and the downloaded temporary path before publication.
        internal async Task<ManagedResult> ApplyAsync(IReadOnlyCollection<Guid> selected, bool photos, bool videos,
            string snapshot, bool removeMissing, IReadOnlyCollection<string> removalPaths, CancellationToken token,
            Func<Guid, Guid, string, CancellationToken, Task<VideoImportDecision>> videoDecision = null)
        {
            var manifest = ReadManifest();
            await RecoverAsync(manifest, token).ConfigureAwait(false);
            var inventory = await InventoryAsync(manifest, selected, photos, videos, token).ConfigureAwait(false);
            var preview = await PreviewAsync(manifest, inventory, token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(snapshot) || !string.Equals(snapshot, preview.Snapshot, StringComparison.Ordinal))
                throw new InvalidOperationException("The refresh preview is stale. Review it again before applying.");
            var requested = removalPaths ?? Array.Empty<string>();
            if ((!removeMissing && requested.Count != 0) || requested.Count != requested.Distinct(StringComparer.Ordinal).Count() ||
                requested.Any(path => !preview.Candidates.Any(candidate => candidate.Path == path)))
                throw new ArgumentException("The selected removal paths do not match the reviewed candidates.");
            var result = new ManagedResult();
            var managedPaths = manifest.Files.ToDictionary(RefreshPath, StringComparer.OrdinalIgnoreCase);
            var total = inventory.Desired.Count + (removeMissing ? requested.Count : 0);
            foreach (var item in inventory.Desired)
            {
                token.ThrowIfCancellationRequested();
                Report("Checking/downloading original", item.AlbumName, item.AssetId + item.Extension, total, result);
                var key = DesiredPath(item);
                ManagedFile record;
                managedPaths.TryGetValue(key, out record);
                if (record != null && (!SameKey(record, item) || !string.Equals(RefreshPath(record), key, StringComparison.Ordinal)))
                {
                    result.Conflicts++;
                    continue;
                }
                var directory = GetDirectory(item.AlbumId, item.AlbumName, true);
                var destination = record == null ? Path.Combine(directory, item.AssetId.ToString("D") + item.Extension) : FullPath(record);
                if (record == null && manifest.Files.Any(file => file.AlbumId == item.AlbumId &&
                    file.AssetId == item.AssetId && file.SourceHash != null))
                {
                    result.Conflicts++;
                    continue;
                }
                EnsureRegularFile(destination);
                if (record == null && File.Exists(destination))
                {
                    result.Conflicts++;
                    continue;
                }
                if (record != null && File.Exists(destination) &&
                    await HashFileAsync(destination, token).ConfigureAwait(false) != record.Hash)
                {
                    result.Conflicts++;
                    continue;
                }
                if (record != null && !File.Exists(destination))
                {
                    await DeletePlaybackAsync(manifest, record, token).ConfigureAwait(false);
                    manifest.Files.Remove(record);
                    managedPaths.Remove(key);
                    Save(manifest);
                    record = null;
                    destination = Path.Combine(directory, item.AssetId.ToString("D") + item.Extension);
                    EnsureRegularFile(destination);
                    if (File.Exists(destination) || Directory.Exists(destination))
                    {
                        result.Conflicts++;
                        continue;
                    }
                }
                if (record != null && !string.IsNullOrWhiteSpace(item.RemoteVersion) && record.RemoteVersion == item.RemoteVersion)
                {
                    if (item.Type == "VIDEO" && videoDecision != null && record.SourceHash == null &&
                        record.ConversionRequestedHash == null)
                    {
                        var decision = await videoDecision(item.AlbumId, item.AssetId, destination, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        await VerifyOriginalAsync(record, token).ConfigureAwait(false);
                        if (decision == VideoImportDecision.Skip)
                        {
                            result.Skipped++;
                            continue;
                        }
                        if (decision == VideoImportDecision.QueueConversion)
                        {
                            record.ConversionRequestedHash = record.Hash;
                            record.ConversionRequestedRemoteVersion = record.RemoteVersion;
                            Save(manifest);
                        }
                        else if (decision != VideoImportDecision.ImportOriginal)
                            throw new InvalidOperationException("Unknown video import decision.");
                    }
                    result.Unchanged++;
                    continue;
                }
                var tempId = Guid.NewGuid().ToString("N");
                var temporary = Path.Combine(directory, "." + tempId + ".partial");
                try
                {
                    using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        await client.CopyOriginalAsync(item.AssetId, file, token).ConfigureAwait(false);
                        await file.FlushAsync(token).ConfigureAwait(false);
                        file.Flush(true);
                    }
                    var hash = await HashFileAsync(temporary, token).ConfigureAwait(false);
                    var decision = item.Type == "VIDEO" && videoDecision != null ?
                        await videoDecision(item.AlbumId, item.AssetId, temporary, token).ConfigureAwait(false) :
                        VideoImportDecision.ImportOriginal;
                    token.ThrowIfCancellationRequested();
                    if (decision == VideoImportDecision.Skip)
                    {
                        result.Skipped++;
                        continue;
                    }
                    if (decision != VideoImportDecision.ImportOriginal && decision != VideoImportDecision.QueueConversion)
                        throw new InvalidOperationException("Unknown video import decision.");
                    EnsureRegularFile(temporary);
                    if (item.Type == "VIDEO" && videoDecision != null &&
                        await HashFileAsync(temporary, token).ConfigureAwait(false) != hash)
                        throw new IOException("The original download changed during the import decision; it was not published.");
                    if (record != null && hash == (record.SourceHash ?? record.Hash))
                    {
                        if (!File.Exists(destination) || await HashFileAsync(destination, token).ConfigureAwait(false) != record.Hash)
                        {
                            result.Conflicts++;
                            continue;
                        }
                        if (record.RemoteVersion != item.RemoteVersion)
                        {
                            record.ConversionRequestedHash = null;
                            record.ConversionRequestedRemoteVersion = null;
                        }
                        record.RemoteVersion = item.RemoteVersion;
                        if (decision == VideoImportDecision.QueueConversion && record.SourceHash == null)
                        {
                            record.ConversionRequestedHash = record.Hash;
                            record.ConversionRequestedRemoteVersion = item.RemoteVersion;
                        }
                        Save(manifest);
                        result.Unchanged++;
                        continue;
                    }
                    if (record == null)
                    {
                        record = new ManagedFile
                        {
                            AlbumId = item.AlbumId, AlbumName = item.AlbumName, AssetId = item.AssetId,
                            Type = item.Type, Extension = item.Extension, Hash = hash, Pending = "create", TempId = tempId
                        };
                        manifest.Files.Add(record);
                        managedPaths.Add(key, record);
                    }
                    else
                    {
                        var next = Path.ChangeExtension(destination, item.Extension);
                        EnsureRegularFile(next);
                        if (record.Extension != item.Extension && (File.Exists(next) || Directory.Exists(next)))
                        {
                            result.Conflicts++;
                            continue;
                        }
                        if (record.Extension != item.Extension)
                            await CheckPlaybackAsync(record, token).ConfigureAwait(false);
                        record.Pending = "replace";
                        record.NextHash = hash;
                        record.TempId = tempId;
                        record.NextExtension = item.Extension;
                    }
                    record.NextRemoteVersion = item.RemoteVersion;
                    record.NextConversionRequested = decision == VideoImportDecision.QueueConversion;
                    Save(manifest);
                    token.ThrowIfCancellationRequested();
                    ExportPaths.EnsureNoLinks(directory);
                    EnsureRegularFile(destination);
                    if (record.Pending == "create")
                    {
                        File.Move(temporary, destination);
                        result.Added++;
                    }
                    else
                    {
                        if (!File.Exists(destination) || await HashFileAsync(destination, token).ConfigureAwait(false) != record.Hash)
                            throw new IOException("A managed file changed during refresh; it was not overwritten.");
                        var next = Path.ChangeExtension(destination, record.NextExtension);
                        EnsureRegularFile(next);
                        if (record.NextExtension == record.Extension) File.Replace(temporary, destination, null);
                        else File.Move(temporary, next);
                        result.Updated++;
                    }
                    await RecoverAsync(manifest, CancellationToken.None, item.AlbumId, item.AssetId).ConfigureAwait(false);
                }
                finally
                {
                    ExportPaths.EnsureNoLinks(directory);
                    if (File.Exists(temporary))
                    {
                        EnsureRegularFile(temporary);
                        File.Delete(temporary);
                    }
                }
            }
            if (removeMissing && requested.Count != 0)
            {
                Report("Rechecking approved removals", null, null, total, result);
                var latest = await InventoryAsync(manifest, selected, photos, videos, token).ConfigureAwait(false);
                foreach (var candidate in preview.Candidates.Where(x => requested.Contains(x.Path)))
                {
                    ManagedFile record;
                    HashSet<Guid> assets;
                    if (!managedPaths.TryGetValue(candidate.Path, out record) ||
                        !latest.Albums.TryGetValue(record.AlbumId, out assets) || assets.Contains(record.AssetId) ||
                        !await client.IsAssetMissingOrInaccessibleAsync(record.AssetId, token).ConfigureAwait(false))
                        throw new InvalidOperationException("A removal candidate is no longer missing; review the refresh again.");
                }
                foreach (var candidate in preview.Candidates.Where(x => requested.Contains(x.Path)))
                {
                    token.ThrowIfCancellationRequested();
                    ManagedFile record;
                    if (!managedPaths.TryGetValue(candidate.Path, out record))
                        throw new InvalidOperationException("A removal candidate changed during refresh.");
                    var path = FullPath(record);
                    EnsureRegularFile(path);
                    if (!File.Exists(path) || await HashFileAsync(path, token).ConfigureAwait(false) != record.Hash)
                        throw new IOException("A removal candidate changed during refresh; it was retained.");
                    File.Delete(path);
                    manifest.Files.Remove(record);
                    managedPaths.Remove(candidate.Path);
                    Save(manifest);
                    result.Removed++;
                    Report("Removing approved managed photos", record.AlbumName, null, total, result);
                }
            }
            Report("Export complete; scan the Emby library", null, null, total, result);
            return result;
        }
        private void Report(string stage, string album, string asset, int total = 0, ManagedResult counts = null) =>
            progress?.Invoke(new ExportProgress { Stage = stage, Album = album, Asset = asset, Total = total, Counts = counts });

        private async Task<ManagedPreview> PreviewAsync(Manifest manifest, Inventory inventory, CancellationToken token)
        {
            var candidates = new List<ManagedCandidate>();
            var observations = new List<string>();
            var retained = 0;
            foreach (var record in manifest.Files.OrderBy(RecordPath, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var path = FullPath(record);
                EnsureRegularFile(path);
                var local = File.Exists(path) ? await HashFileAsync(path, token).ConfigureAwait(false) : "missing";
                observations.Add(RecordPath(record) + "|" + local);
                HashSet<Guid> assets;
                if (record.Type != "IMAGE") continue;
                if (!inventory.Albums.TryGetValue(record.AlbumId, out assets))
                {
                    retained++;
                    continue;
                }
                if (assets.Contains(record.AssetId)) continue;
                if (local != record.Hash) { retained++; continue; }
                if (await client.IsAssetMissingOrInaccessibleAsync(record.AssetId, token).ConfigureAwait(false))
                    candidates.Add(new ManagedCandidate { Path = RecordPath(record), AssetId = record.AssetId });
                else retained++;
            }
            var fingerprint = JsonSerializer.Serialize(new
            {
                Manifest = manifest,
                client.AccountBinding,
                Selected = inventory.Selected.OrderBy(x => x).ToArray(),
                inventory.Photos,
                inventory.Videos,
                Desired = inventory.Desired.OrderBy(x => x.AlbumId).ThenBy(x => x.AssetId)
                    .ThenBy(x => x.Type, StringComparer.Ordinal).ThenBy(x => x.Extension, StringComparer.Ordinal).ToArray(),
                Observations = observations,
                Candidates = candidates
            });
            return new ManagedPreview { Snapshot = HashBytes(Encoding.UTF8.GetBytes(fingerprint)), Candidates = candidates, Retained = retained };
        }

        private async Task<Inventory> InventoryAsync(Manifest manifest, IReadOnlyCollection<Guid> selected, bool photos, bool videos, CancellationToken token)
        {
            Report("Reading Immich album inventory", null, null);
            if (selected == null || selected.Contains(Guid.Empty) || selected.Distinct().Count() != selected.Count)
                throw new ArgumentException("Selected album IDs must be distinct.");
            var albums = await client.GetAlbumsAsync(token).ConfigureAwait(false);
            var byId = albums.ToDictionary(x => x.Id);
            foreach (var id in selected)
                if (!byId.ContainsKey(id)) throw new InvalidOperationException("A selected album is unavailable to the Immich account.");
            var inventory = new Inventory { Selected = selected.ToArray(), Photos = photos, Videos = videos };
            foreach (var id in selected.Concat(manifest.Files.Select(x => x.AlbumId)).Distinct())
            {
                ImmichAlbum album;
                if (!byId.TryGetValue(id, out album)) continue;
                Report("Reading complete album inventory", album.Name, null);
                var assets = await client.GetAlbumAssetsAsync(album, token).ConfigureAwait(false);
                inventory.Albums.Add(id, new HashSet<Guid>(assets.Select(x => x.Id)));
                if (!selected.Contains(id)) continue;
                foreach (var asset in assets)
                    if ((asset.Type == "IMAGE" && photos) || (asset.Type == "VIDEO" && videos))
                        inventory.Desired.Add(new DesiredFile
                        {
                            AlbumId = album.Id, AlbumName = album.Name, AssetId = asset.Id,
                            Type = asset.Type, Extension = ExportPaths.GetExtension(asset),
                            RemoteVersion = string.IsNullOrWhiteSpace(asset.Checksum) ? asset.UpdatedAt : asset.Checksum
                        });
            }
            return inventory;
        }

        private Manifest ReadManifest()
        {
            try { return ReadManifestCore(); }
            catch (UnauthorizedAccessException error) { throw ManifestAccessError("read", error); }
        }

        private Manifest ReadManifestCore()
        {
            ExportPaths.ValidateRoot(root, false);
            EnsureRegularFile(manifestPath);
            if (!IsInitialized)
                throw new InvalidOperationException("Managed tracking is not enabled for this output directory.");
            if (new FileInfo(manifestPath).Length > MaxManifestBytes)
                throw new InvalidDataException("The managed export manifest is too large.");
            var value = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (value != null && value.Version != 2)
                throw new InvalidDataException("Unsupported managed export manifest version. Use a new dedicated output directory; existing files will not be migrated.");
            if (value == null || value.Root != root || string.IsNullOrWhiteSpace(value.Server) ||
                (client != null && value.Server != client.ServerIdentity) || value.Files == null)
                throw new InvalidDataException("The managed export manifest does not match this root and Immich server.");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in value.Files)
            {
                if (file == null || file.AlbumId == Guid.Empty || file.AssetId == Guid.Empty || file.AlbumName == null ||
                    (file.Type != "IMAGE" && file.Type != "VIDEO") || !IsHash(file.Hash) ||
                    ExportPaths.GetExtension(new ImmichAsset { Type = file.Type, OriginalFileName = "file" + file.Extension }) != file.Extension ||
                    (!string.IsNullOrEmpty(file.Pending) && file.Pending != "create" && file.Pending != "replace" && file.Pending != "convert") ||
                    (file.Pending == "replace" && !IsHash(file.NextHash)) ||
                    (!string.IsNullOrEmpty(file.Pending) && !Guid.TryParseExact(file.TempId, "N", out _)) ||
                    (file.SourceExtension != null &&
                        ExportPaths.GetExtension(new ImmichAsset { Type = file.Type, OriginalFileName = "file" + file.SourceExtension }) != file.SourceExtension) ||
                    (file.SourceHash != null && (file.Type != "VIDEO" || !IsHash(file.SourceHash) || file.SourceExtension == null || file.Extension != ".mp4")) ||
                    (file.SourceHash == null && file.SourceExtension != null && file.SourceExtension != file.Extension) ||
                    (file.ConversionRequestedHash != null && (file.Type != "VIDEO" || !IsHash(file.ConversionRequestedHash))) ||
                    (file.NextConversionRequested && (file.Type != "VIDEO" || (file.Pending != "create" && file.Pending != "replace"))) ||
                    (file.NextExtension != null &&
                        ExportPaths.GetExtension(new ImmichAsset { Type = file.Type, OriginalFileName = "file" + file.NextExtension }) != file.NextExtension) ||
                    (file.Pending == "convert" && (file.Type != "VIDEO" || file.NextExtension != ".mp4" ||
                        (file.NextHash != null && !IsHash(file.NextHash)))) ||
                    (file.PlaybackHash != null && (!IsHash(file.PlaybackHash) || !IsHash(file.PlaybackOriginalHash))) ||
                    (file.PlaybackPendingHash != null && (!IsHash(file.PlaybackPendingHash) ||
                        !IsHash(file.PlaybackPendingOriginalHash) || !Guid.TryParseExact(file.PlaybackTempId, "N", out _))) ||
                    (file.PlaybackTempId != null && (!Guid.TryParseExact(file.PlaybackTempId, "N", out _) ||
                        !IsHash(file.PlaybackPendingOriginalHash))) ||
                    !paths.Add(RecordPath(file)))
                    throw new InvalidDataException("The managed export manifest contains an invalid entry.");
            }
            return value;
        }

        private async Task RecoverAsync(Manifest manifest, CancellationToken token, Guid? onlyAlbum = null, Guid? onlyAsset = null)
        {
            await RecoverPlaybackAsync(manifest, token, onlyAlbum, onlyAsset).ConfigureAwait(false);
            foreach (var record in manifest.Files.Where(x => !string.IsNullOrEmpty(x.Pending) &&
                (!onlyAlbum.HasValue || x.AlbumId == onlyAlbum.Value) &&
                (!onlyAsset.HasValue || x.AssetId == onlyAsset.Value)).ToArray())
            {
                token.ThrowIfCancellationRequested();
                var path = FullPath(record);
                var directory = Path.GetDirectoryName(path);
                var conversion = record.Pending == "convert";
                var temp = Path.Combine(directory, "." + record.TempId + (conversion ? ".partial.mp4" : ".partial"));
                EnsureRegularFile(path);
                EnsureRegularFile(temp);
                var current = File.Exists(path) ? await HashFileAsync(path, token).ConfigureAwait(false) : null;
                var expectedTemporaryHash = record.Pending == "create" ? record.Hash : record.NextHash;
                if (File.Exists(temp) && expectedTemporaryHash != null &&
                    await HashFileAsync(temp, token).ConfigureAwait(false) != expectedTemporaryHash)
                    throw new IOException("An interrupted export temporary file was modified.");
                if (record.Pending == "create")
                {
                    if (current == record.Hash)
                    {
                        record.RemoteVersion = record.NextRemoteVersion;
                        SetConversionRequest(record);
                    }
                    else if (current == null) manifest.Files.Remove(record);
                    else throw new IOException("An interrupted export conflicts with an existing file.");
                }
                else
                {
                    var extension = record.NextExtension ?? record.Extension;
                    var destination = Path.ChangeExtension(path, extension);
                    EnsureRegularFile(destination);
                    var published = extension == record.Extension ? current :
                        (File.Exists(destination) ? await HashFileAsync(destination, token).ConfigureAwait(false) : null);
                    if (record.NextHash != null && published == record.NextHash)
                    {
                        if (extension != record.Extension && current != null && current != record.Hash)
                            throw new IOException("The old exported file was modified during publication; both files were retained.");
                        if (conversion || extension != record.Extension)
                            await DeletePlaybackAsync(manifest, record, token).ConfigureAwait(false);
                        if (extension != record.Extension && current != null)
                        {
                            await VerifyOriginalAsync(record, token).ConfigureAwait(false);
                            File.Delete(path);
                        }
                        if (conversion)
                        {
                            record.SourceExtension = record.SourceExtension ?? record.Extension;
                            record.SourceHash = record.SourceHash ?? record.Hash;
                        }
                        else
                        {
                            record.SourceExtension = extension;
                            record.SourceHash = null;
                            record.RemoteVersion = record.NextRemoteVersion;
                        }
                        record.Extension = extension;
                        record.Hash = record.NextHash;
                        if (conversion)
                        {
                            record.ConversionRequestedHash = null;
                            record.ConversionRequestedRemoteVersion = null;
                            manifest.NeedsConversionScan = true;
                        }
                        else SetConversionRequest(record);
                    }
                    else if (current != record.Hash || (extension != record.Extension && published != null))
                        throw new IOException("An interrupted update conflicts with an existing file.");
                }
                if (File.Exists(temp)) File.Delete(temp);
                record.Pending = null;
                record.NextHash = null;
                record.NextExtension = null;
                record.NextRemoteVersion = null;
                record.NextConversionRequested = false;
                record.TempId = null;
                Save(manifest);
            }
        }

        private static void SetConversionRequest(ManagedFile record)
        {
            record.ConversionRequestedHash = record.NextConversionRequested ? record.Hash : null;
            record.ConversionRequestedRemoteVersion = record.NextConversionRequested ? record.RemoteVersion : null;
        }

        private void Save(Manifest manifest)
        {
            ExportPaths.EnsureNoLinks(root);
            EnsureRegularFile(manifestPath);
            var temp = Path.Combine(root, "." + Guid.NewGuid().ToString("N") + ".manifest.tmp");
            try
            {
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
                if (bytes.Length > MaxManifestBytes) throw new InvalidDataException("The managed export manifest is too large.");
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                File.Replace(temp, manifestPath, null);
            }
            catch (UnauthorizedAccessException error) { throw ManifestAccessError("replace", error); }
            catch (IOException error) { throw ManifestWriteError("replace", error); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private UnauthorizedAccessException ManifestAccessError(string operation, UnauthorizedAccessException error) =>
            new UnauthorizedAccessException("Cannot " + operation + " the managed Export manifest '" + manifestPath +
                "'. Check the Emby service account's directory and file permissions and, in a container, the mount's write access. " +
                "Access denied is not a missing manifest; factory reset does not change filesystem permissions. " + error.Message, error);

        private IOException ManifestWriteError(string operation, IOException error) =>
            new IOException("Cannot " + operation + " the managed Export manifest '" + manifestPath +
                "'. The Export directory must allow file creation and replacement by the Emby service account. " +
                "Check for a read-only mount, an existing conflicting path, or a filesystem error; existing content is not adopted. " +
                error.Message, error);

        private string FullPath(ManagedFile file) => Path.Combine(GetDirectory(file.AlbumId, file.AlbumName, false), file.AssetId.ToString("D") + file.Extension);
        private string RecordPath(ManagedFile file) => Path.Combine("albums",
            ExportPaths.GetAlbumDirectory(new ImmichAlbum(file.AlbumId, file.AlbumName, 0, null)), file.AssetId.ToString("D") + file.Extension);
        private string RefreshPath(ManagedFile file) => Path.ChangeExtension(RecordPath(file), file.SourceExtension ?? file.Extension);
        private string DesiredPath(DesiredFile file) => Path.Combine("albums",
            ExportPaths.GetAlbumDirectory(new ImmichAlbum(file.AlbumId, file.AlbumName, 0, null)), file.AssetId.ToString("D") + file.Extension);
        private string GetDirectory(Guid album, string name, bool create)
        {
            ExportPaths.EnsureNoLinks(root);
            var group = Path.Combine(root, "albums");
            if (Directory.Exists(group)) ExportPaths.EnsureNoLinks(group);
            if (create) Directory.CreateDirectory(group);
            var directory = Path.Combine(group, ExportPaths.GetAlbumDirectory(new ImmichAlbum(album, name, 0, null)));
            if (Directory.Exists(directory)) ExportPaths.EnsureNoLinks(directory);
            if (create) Directory.CreateDirectory(directory);
            if (Directory.Exists(directory)) ExportPaths.EnsureNoLinks(directory);
            return directory;
        }
        private void EnsureRegularFile(string path)
        {
            var directory = Path.GetDirectoryName(path);
            var existing = new DirectoryInfo(directory);
            while (existing != null && !existing.Exists) existing = existing.Parent;
            if (existing == null) throw new DirectoryNotFoundException("The managed export parent is unavailable.");
            ExportPaths.EnsureNoLinks(existing.FullName);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Managed export paths must not contain symbolic links.");
        }
        private static bool SameKey(ManagedFile file, DesiredFile desired) =>
            file.AlbumId == desired.AlbumId && file.AssetId == desired.AssetId && file.Type == desired.Type &&
            (file.SourceExtension ?? file.Extension) == desired.Extension;
        private static bool IsHash(string value) => value != null && value.Length == 64 && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        private static async Task<string> HashFileAsync(string path, CancellationToken token)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            {
                var buffer = new byte[81920];
                int count;
                while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
                    sha.TransformBlock(buffer, 0, count, buffer, 0);
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }
        private static string HashBytes(byte[] data)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        private sealed class Inventory
        {
            public Guid[] Selected { get; set; }
            public bool Photos { get; set; }
            public bool Videos { get; set; }
            public Dictionary<Guid, HashSet<Guid>> Albums { get; } = new Dictionary<Guid, HashSet<Guid>>();
            public List<DesiredFile> Desired { get; } = new List<DesiredFile>();
        }
        private sealed class DesiredFile
        {
            public Guid AlbumId { get; set; }
            public string AlbumName { get; set; }
            public Guid AssetId { get; set; }
            public string Type { get; set; }
            public string Extension { get; set; }
            public string RemoteVersion { get; set; }
        }
        internal sealed class Manifest
        {
            public int Version { get; set; }
            public string Root { get; set; }
            public string Server { get; set; }
            public bool NeedsConversionScan { get; set; }
            public List<ManagedFile> Files { get; set; } = new List<ManagedFile>();
        }
        internal sealed class PendingVideoConversion
        {
            public Guid AlbumId { get; set; }
            public Guid AssetId { get; set; }
            public string Hash { get; set; }
            public string RemoteVersion { get; set; }
        }
        internal sealed class VideoThumbnailSource
        {
            internal Guid AlbumId { get; set; }
            internal Guid AssetId { get; set; }
        }
        internal enum VideoImportDecision
        {
            ImportOriginal,
            QueueConversion,
            Skip
        }
        internal sealed class ManagedFile
        {
            public Guid AlbumId { get; set; }
            public string AlbumName { get; set; }
            public Guid AssetId { get; set; }
            public string Type { get; set; }
            public string Extension { get; set; }
            public string Hash { get; set; }
            public string RemoteVersion { get; set; }
            public string SourceExtension { get; set; }
            // For converted exports, Hash owns the MP4; SourceHash/RemoteVersion still identify the Immich original.
            public string SourceHash { get; set; }
            public string NextExtension { get; set; }
            public string NextRemoteVersion { get; set; }
            public string ConversionRequestedHash { get; set; }
            public string ConversionRequestedRemoteVersion { get; set; }
            public bool NextConversionRequested { get; set; }
            public string PlaybackHash { get; set; }
            public string PlaybackOriginalHash { get; set; }
            public string PlaybackPendingHash { get; set; }
            public string PlaybackPendingOriginalHash { get; set; }
            public string PlaybackTempId { get; set; }
            public string Pending { get; set; }
            public string NextHash { get; set; }
            public string TempId { get; set; }
        }
    }

    public sealed class ManagedPreview
    {
        public string Snapshot { get; set; }
        public List<ManagedCandidate> Candidates { get; set; } = new List<ManagedCandidate>();
        public int Retained { get; set; }
    }
    public sealed class ManagedCandidate
    {
        public string Path { get; set; }
        public Guid AssetId { get; set; }
    }
    public sealed class ManagedResult
    {
        public int Added { get; set; }
        public int Updated { get; set; }
        public int Unchanged { get; set; }
        public int Conflicts { get; set; }
        public int Removed { get; set; }
        public int Skipped { get; set; }
    }
}
