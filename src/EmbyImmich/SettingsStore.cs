using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace EmbyImmich
{
    internal sealed class SettingsStore
    {
        private readonly object gate = new object();
        private readonly string path;

        internal SettingsStore(string path) => this.path = path;

        internal ImmichConfiguration Read()
        {
            lock (gate)
            {
                try
                {
                    return JsonSerializer.Deserialize<ImmichConfiguration>(File.ReadAllText(path, Encoding.UTF8))
                        ?? throw new InvalidDataException("The EmbyImmich settings file is invalid.");
                }
                catch (FileNotFoundException) { return new ImmichConfiguration(); }
                catch (DirectoryNotFoundException) { return new ImmichConfiguration(); }
            }
        }

        internal void Save(ImmichConfiguration settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            lock (gate)
            {
                var existing = Read();
                settings.ImageRiskAcknowledgementVersion = existing.ImageRiskAcknowledgementVersion;
                if (string.IsNullOrEmpty(settings.ApiKey))
                {
                    if (!string.Equals(settings.ServerUrl, existing.ServerUrl, StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Enter the API key when changing the Immich server URL.");
                    settings.ApiKey = existing.ApiKey;
                }
                Uri uri;
                if (!Uri.TryCreate(settings.ServerUrl, UriKind.Absolute, out uri))
                    throw new ArgumentException("Specify an absolute Immich server URL.");
                using (var client = new ImmichClient(uri, settings.ApiKey, settings.AllowInsecureHttp)) { }
                settings.DirectLibraryName = ImmichLibraryNames.Validate(
                    settings.DirectLibraryName ?? existing.DirectLibraryName ?? ImmichLibraryNames.DefaultDirect, "Direct library name");
                settings.ExportLibraryName = ImmichLibraryNames.Validate(
                    settings.ExportLibraryName ?? existing.ExportLibraryName ?? ImmichLibraryNames.DefaultExport, "Export library name");
                if (string.Equals(settings.DirectLibraryName, settings.ExportLibraryName, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Direct and Export library names must be different.");
                settings.AlbumNames = SameConnection(existing, settings)
                    ? existing.AlbumNames ?? new System.Collections.Generic.List<ImmichAlbumName>()
                    : new System.Collections.Generic.List<ImmichAlbumName>();
                if (!string.IsNullOrWhiteSpace(settings.AlbumIds)) ImmichService.ParseAlbumIds(settings.AlbumIds);
                if (!string.IsNullOrWhiteSpace(settings.DirectAlbumIds)) ImmichService.ParseAlbumIds(settings.DirectAlbumIds);
                if (!string.IsNullOrWhiteSpace(settings.DisabledAlbumIds)) ImmichService.ParseAlbumIds(settings.DisabledAlbumIds);
                if (!string.IsNullOrWhiteSpace(settings.DisabledAlbumIds))
                {
                    var enabled = new[] { settings.AlbumIds, settings.DirectAlbumIds }.Where(value => !string.IsNullOrWhiteSpace(value))
                        .SelectMany(ImmichService.ParseAlbumIds);
                    if (ImmichService.ParseAlbumIds(settings.DisabledAlbumIds).Intersect(enabled).Any())
                        throw new ArgumentException("An album cannot be both disabled and enabled. Select a delivery mode to enable it again.");
                }
                if (settings.EnableNativeDirect && !string.IsNullOrWhiteSpace(settings.EmbyPublicUrl))
                    EmbyLoopbackUrl.Validate(settings.EmbyPublicUrl);
                ExportSchedule.Validate(settings);
                if (ExportSchedule.Same(existing, settings))
                {
                    settings.ExportScheduleNextAt = existing.ExportScheduleNextAt;
                    settings.ExportScheduleMessage = existing.ExportScheduleMessage;
                }
                else
                {
                    settings.ExportScheduleNextAt = ExportSchedule.Next(settings, DateTimeOffset.UtcNow, TimeZoneInfo.Local);
                    settings.ExportScheduleMessage = null;
                }
                Write(settings);
            }
        }
        internal void UpdateAlbumNames(ImmichConfiguration expected, System.Collections.Generic.IReadOnlyCollection<ImmichAlbum> albums)
        {
            lock (gate)
            {
                var current = Read();
                if (!SameConnection(expected, current)) return;
                var names = (current.AlbumNames ?? new System.Collections.Generic.List<ImmichAlbumName>()).ToDictionary(item => item.Id);
                foreach (var album in albums) names[album.Id] = new ImmichAlbumName { Id = album.Id, Name = album.Name };
                var retained = new System.Collections.Generic.HashSet<Guid>(new[] { current.AlbumIds, current.DirectAlbumIds, current.DisabledAlbumIds }
                    .Where(value => !string.IsNullOrWhiteSpace(value)).SelectMany(ImmichService.ParseAlbumIds));
                retained.UnionWith(albums.Select(album => album.Id));
                current.AlbumNames = names.Values.Where(item => retained.Contains(item.Id)).ToList();
                Write(current);
            }
        }
        private static bool SameConnection(ImmichConfiguration first, ImmichConfiguration second) =>
            string.Equals(first.ServerUrl, second.ServerUrl, StringComparison.OrdinalIgnoreCase) &&
            first.ApiKey == second.ApiKey && first.AllowInsecureHttp == second.AllowInsecureHttp;

        internal void Reset() { lock (gate) Plugin.DeleteSettingsFile(path); }

        internal void AcknowledgeImageRisk()
        {
            lock (gate)
            {
                var settings = Read();
                settings.ImageRiskAcknowledgementVersion = ImageRisk.CurrentVersion;
                Write(settings);
            }
        }

        internal void ResetLibraries()
        {
            lock (gate)
            {
                var settings = Read();
                SetupService.ClearLibrarySelections(settings);
                Write(settings);
            }
        }

        internal void UpdateSchedule(ImmichConfiguration expected, DateTimeOffset? next, string message)
        {
            lock (gate)
            {
                var current = Read();
                if (!ExportSchedule.Same(expected, current)) return;
                current.ExportScheduleNextAt = next;
                current.ExportScheduleMessage = message;
                Write(current);
            }
        }

        private void Write(ImmichConfiguration settings)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(settings), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
