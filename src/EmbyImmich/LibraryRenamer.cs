using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

namespace EmbyImmich
{
    internal sealed class LibraryRenamer
    {
        private readonly ILibraryManager library;
        private readonly CreatedLibraries ownership;
        private readonly Func<string, string, CancellationToken, Task> rename;
        private readonly IUserManager users;

        internal LibraryRenamer(ILibraryManager library, CreatedLibraries ownership,
            Func<string, string, CancellationToken, Task> rename, IUserManager users = null)
        {
            this.library = library;
            this.ownership = ownership;
            this.rename = rename;
            this.users = users;
        }

        internal async Task ReconcileAsync(ImmichConfiguration settings, string directAlbums, CancellationToken token)
        {
            var targets = new[]
            {
                new { Kind = "Direct", Path = directAlbums, Name = ImmichLibraryNames.Validate(settings.DirectLibraryName ?? ImmichLibraryNames.DefaultDirect, "Direct library name") },
                new { Kind = "Export", Path = string.IsNullOrWhiteSpace(settings.OutputRoot) || !Path.IsPathRooted(settings.OutputRoot)
                    ? null : Path.Combine(Path.GetFullPath(settings.OutputRoot), "albums"),
                    Name = ImmichLibraryNames.Validate(settings.ExportLibraryName ?? ImmichLibraryNames.DefaultExport, "Export library name") }
            };
            if (string.Equals(targets[0].Name, targets[1].Name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Direct and Export library names must be different.");

            var folders = library.GetVirtualFolders();
            var plans = new List<(string Kind, string Path, string Name, string Id, string OldName, string Options)>();
            foreach (var target in targets)
            {
                if (target.Path == null) continue;
                var matching = folders.Where(folder => folder.Locations != null && folder.Locations.Any(path =>
                    ExportLibraryService.Covers(path, target.Path) || ExportLibraryService.Covers(target.Path, path))).ToArray();
                if (matching.Length == 0) continue;
                if (matching.Length != 1)
                    throw new InvalidOperationException(target.Kind + " has overlapping Emby libraries. Resolve the locations before renaming.");
                var folder = matching[0];
                if (string.Equals(folder.Name, target.Name, StringComparison.Ordinal)) continue;
                if (folder.Locations.Length != 1 ||
                    !ExportLibraryService.Covers(folder.Locations[0], target.Path) ||
                    !ExportLibraryService.Covers(target.Path, folder.Locations[0]) ||
                    !ownership.Owns(target.Kind, folder, target.Path))
                    throw new InvalidOperationException(target.Kind + " library is not proven plugin-owned at its exact recorded location. Rename it manually in Emby; unrelated libraries are never renamed.");
                if (folders.Any(other => !ReferenceEquals(other, folder) &&
                    string.Equals(other.Name, target.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(target.Kind + " library name is already in use. Choose a different name.");
                plans.Add((target.Kind, target.Path, target.Name, folder.ItemId, folder.Name, JsonSerializer.Serialize(folder.LibraryOptions)));
            }

            foreach (var plan in plans)
            {
                token.ThrowIfCancellationRequested();
                var current = library.GetVirtualFolders();
                var folder = current.SingleOrDefault(item => item.ItemId == plan.Id);
                if (folder == null || !ownership.Owns(plan.Kind, folder, plan.Path) ||
                    folder.Locations?.Length != 1 ||
                    !ExportLibraryService.Covers(folder.Locations[0], plan.Path) ||
                    !ExportLibraryService.Covers(plan.Path, folder.Locations[0]) ||
                    !string.Equals(folder.Name, plan.OldName, StringComparison.Ordinal) ||
                    current.Any(other => other.ItemId != folder.ItemId &&
                        string.Equals(other.Name, plan.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("The " + plan.Kind + " library changed during rename. Reload settings and retry.");

                var access = SnapshotAccess();
                await rename(plan.Id, plan.Name, token).ConfigureAwait(false);
                var after = library.GetVirtualFolders().SingleOrDefault(item => item.ItemId == plan.Id);
                if (after == null || !string.Equals(after.Name, plan.Name, StringComparison.Ordinal) ||
                    after.Locations?.Length != 1 || !ExportLibraryService.Covers(after.Locations[0], plan.Path) ||
                    !ExportLibraryService.Covers(plan.Path, after.Locations[0]) ||
                    JsonSerializer.Serialize(after.LibraryOptions) != plan.Options || SnapshotAccess() != access)
                    throw new InvalidOperationException("Emby did not confirm the " + plan.Kind + " rename with the same identity, location, options and user library access. Check Emby's library settings and access before retrying.");
            }
        }

        private string SnapshotAccess()
        {
            if (users == null) return "";
            return JsonSerializer.Serialize(users.GetUserList(new UserQuery()).OrderBy(user => user.InternalId).Select(user =>
            {
                var policy = users.GetUserPolicy(user) ?? throw new InvalidOperationException("An Emby user policy is unavailable; library access cannot be verified.");
                return new { user.InternalId, policy.IsAdministrator, policy.IsDisabled, policy.EnableAllFolders,
                    EnabledFolders = (policy.EnabledFolders ?? Array.Empty<string>()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                    ExcludedSubFolders = (policy.ExcludedSubFolders ?? Array.Empty<string>()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                    DeletableFolders = (policy.EnableContentDeletionFromFolders ?? Array.Empty<string>()).OrderBy(id => id, StringComparer.Ordinal).ToArray() };
            }).ToArray());
        }

        internal static async Task RenameViaEmbyAsync(IServerApplicationHost host, string token, string id, string name,
            CancellationToken cancellationToken, HttpMessageHandler transport = null)
        {
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("An authenticated Emby administrator session is required to rename existing libraries.");
            var local = host.GetLocalApiUrl("127.0.0.1");
            if (!Uri.TryCreate(local, UriKind.Absolute, out var uri) ||
                !IPAddress.TryParse(uri.Host, out var address) || !IPAddress.IsLoopback(address) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException("Emby's local API URL is unavailable. Rename the library in Emby manually.");
            var endpoint = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/Library/VirtualFolders/Name");
            using (var handler = transport ?? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) })
            using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                request.Headers.Add("X-Emby-Token", token);
                request.Content = new StringContent(JsonSerializer.Serialize(new { Id = id, NewName = name }), Encoding.UTF8, "application/json");
                using (var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false))
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidOperationException("Emby rejected the library rename (HTTP " + (int)response.StatusCode + "). Check administrator access or rename it manually in Emby.");
            }
        }
    }
}
