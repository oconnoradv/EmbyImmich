using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace EmbyImmich
{
    internal sealed class PersonalPolicy
    {
        public bool Enabled { get; set; }
        public bool AcknowledgedImageExposure { get; set; }
        public bool AllowAllActiveUsers { get; set; }
        public List<Guid> EligibleUserIds { get; set; } = new List<Guid>();
        public bool AllowAlbums { get; set; }
        public bool AllowTimeline { get; set; }
        public bool AllowFavorites { get; set; }
        public string ExportBaseDirectory { get; set; }
    }

    internal sealed class PersonalAccount
    {
        public string ApiKey { get; set; }
        public string ServerUrl { get; set; }
        public bool AllowInsecureHttp { get; set; }
        public bool ShowAlbums { get; set; }
        public bool ShowTimeline { get; set; }
        public bool ShowFavorites { get; set; }
    }

    internal sealed class PersonalState
    {
        public PersonalPolicy Policy { get; set; } = new PersonalPolicy();
        public Dictionary<Guid, PersonalAccount> Accounts { get; set; } = new Dictionary<Guid, PersonalAccount>();
        public Dictionary<Guid, PersonalDirectory> Directories { get; set; } = new Dictionary<Guid, PersonalDirectory>();
    }

    internal sealed class PersonalDirectory
    {
        public string BaseDirectory { get; set; }
        public string Name { get; set; }
        public string Marker { get; set; }
    }

    internal sealed class PersonalAccountStore
    {
        private readonly object sync = new object();
        private readonly string path;
        private string DirectoryOwnershipPath => path + ".directories.json";
        internal PersonalAccountStore(string path) => this.path = path ?? throw new ArgumentNullException(nameof(path));

        internal PersonalState Read()
        {
            lock (sync)
            {
                PersonalState state;
                try { state = JsonSerializer.Deserialize<PersonalState>(ReadFile(path)); }
                catch (FileNotFoundException) { state = new PersonalState(); }
                catch (DirectoryNotFoundException) { state = new PersonalState(); }
                Dictionary<Guid, PersonalDirectory> retained;
                try
                {
                    retained = JsonSerializer.Deserialize<Dictionary<Guid, PersonalDirectory>>(ReadFile(DirectoryOwnershipPath))
                        ?? throw new InvalidDataException("Personal directory ownership records are invalid.");
                }
                catch (FileNotFoundException) { retained = new Dictionary<Guid, PersonalDirectory>(); }
                catch (DirectoryNotFoundException) { retained = new Dictionary<Guid, PersonalDirectory>(); }
                if (state?.Directories != null)
                    foreach (var entry in retained)
                        if (!state.Directories.ContainsKey(entry.Key)) state.Directories.Add(entry.Key, entry.Value);
                if (state?.Policy?.EligibleUserIds == null || state.Accounts == null || state.Directories == null ||
                    state.Policy.EligibleUserIds.Any(id => id == Guid.Empty) ||
                    state.Directories.Any(item => item.Key == Guid.Empty || item.Value == null ||
                        string.IsNullOrWhiteSpace(item.Value.BaseDirectory) || !Path.IsPathRooted(item.Value.BaseDirectory) ||
                        string.IsNullOrWhiteSpace(item.Value.Name) || string.IsNullOrWhiteSpace(item.Value.Marker)) ||
                    state.Accounts.Any(item => item.Key == Guid.Empty || item.Value == null ||
                        string.IsNullOrWhiteSpace(item.Value.ApiKey) || string.IsNullOrWhiteSpace(item.Value.ServerUrl)) ||
                    (state.Policy.Enabled && !state.Policy.AcknowledgedImageExposure))
                    throw new InvalidDataException("Personal account settings are invalid.");
                return state;
            }
        }

        internal void SavePolicy(PersonalPolicy policy)
        {
            if (policy == null || policy.EligibleUserIds == null || policy.EligibleUserIds.Any(id => id == Guid.Empty))
                throw new ArgumentException("Invalid personal account policy.");
            if (policy.Enabled && !policy.AcknowledgedImageExposure)
                throw new ArgumentException("Acknowledge the cached-image exposure before enabling personal account linking.");
            lock (sync) { var state = Read(); state.Policy = policy; Write(state); }
        }

        internal void SaveAccount(Guid user, PersonalAccount account)
        {
            if (user == Guid.Empty || account == null || string.IsNullOrWhiteSpace(account.ApiKey) ||
                string.IsNullOrWhiteSpace(account.ServerUrl)) throw new ArgumentException("Invalid personal account.");
            lock (sync) { var state = Read(); state.Accounts[user] = account; Write(state); }
        }

        internal void PrepareDirectory(Guid user, string name, string baseDirectory, string sharedExport)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory)) return;
            lock (sync)
            {
                var state = Read();
                PersonalDirectory previous;
                state.Directories.TryGetValue(user, out previous);
                var prepared = PersonalDirectories.Prepare(user, name, baseDirectory, sharedExport, previous);
                if (previous != prepared) { state.Directories[user] = prepared; Write(state); }
            }
        }

        internal int Reset()
        {
            lock (sync)
            {
                var directories = Read().Directories;
                if (directories.Count != 0) WriteFile(DirectoryOwnershipPath, JsonSerializer.Serialize(directories));
                var retained = 0;
                foreach (var entry in directories)
                    if (!PersonalDirectories.ResetPrepared(entry.Key, entry.Value)) retained++;
                Plugin.DeleteSettingsFile(path);
                return retained;
            }
        }

        internal int ResetDirectorySelection()
        {
            lock (sync)
            {
                var state = Read();
                var retained = 0;
                foreach (var entry in state.Directories)
                    if (!PersonalDirectories.ResetPrepared(entry.Key, entry.Value)) retained++;
                state.Policy.ExportBaseDirectory = null;
                Write(state);
                return retained;
            }
        }

        private void Write(PersonalState state) => WriteFile(path, JsonSerializer.Serialize(state));

        private static string ReadFile(string path)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                new FileInfo(path).Length > 4 * 1024 * 1024)
                throw new InvalidDataException("Personal settings and directory ownership must be regular, bounded files.");
            ExportPaths.EnsureNoLinks(Path.GetDirectoryName(path));
            return File.ReadAllText(path, Encoding.UTF8);
        }

        private static void WriteFile(string path, string contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            ExportPaths.EnsureNoLinks(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, contents, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
