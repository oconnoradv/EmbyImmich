using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Users;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class LibraryRenamerTests
    {
        [Fact]
        public async Task RenamesOnlyRecordedLibrariesAndPreservesIdentityPathsAndOptions()
        {
            using (var fixture = new Fixture())
            {
                var direct = fixture.Add("Direct", "7", fixture.Direct, "Immich direct", true);
                var export = fixture.Add("Export", "8", fixture.Export, "Immich exports", true);
                var unrelated = fixture.Add("Export", "9", Path.Combine(fixture.Root, "unrelated", "albums"), "Other", false);
                var calls = new List<string>();
                var renamer = fixture.Renamer((id, name, _) =>
                {
                    calls.Add(id);
                    fixture.Folders.Single(folder => folder.ItemId == id).Name = name;
                    return Task.CompletedTask;
                });
                await renamer.ReconcileAsync(fixture.Settings, fixture.Direct, CancellationToken.None);
                Assert.Equal(new[] { "7", "8" }, calls);
                Assert.Equal("Family direct", direct.Name);
                Assert.Equal("Family export", export.Name);
                Assert.Equal("Other", unrelated.Name);
                Assert.Equal("7", direct.ItemId);
                Assert.Equal("8", export.ItemId);
                Assert.Equal(fixture.Direct, Assert.Single(direct.Locations));
                Assert.Equal(fixture.Export, Assert.Single(export.Locations));
                Assert.True(direct.LibraryOptions.EnablePhotos);
                Assert.Equal(2, fixture.Receipts.Read().Count);
            }
        }

        [Fact]
        public async Task CollisionOrUnownedLibraryBlocksBeforeAnyRename()
        {
            using (var fixture = new Fixture())
            {
                fixture.Add("Direct", "7", fixture.Direct, "Immich direct", true);
                fixture.Add("Export", "8", fixture.Export, "An unrelated export", false);
                var calls = 0;
                var renamer = fixture.Renamer((_, __, ___) => { calls++; return Task.CompletedTask; });
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    renamer.ReconcileAsync(fixture.Settings, fixture.Direct, CancellationToken.None));
                Assert.Contains("not proven plugin-owned", error.Message);
                Assert.Equal(0, calls);
                fixture.Folders.RemoveAt(1);
                fixture.Add("Export", "9", Path.Combine(fixture.Root, "other", "albums"), "family DIRECT", false);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    renamer.ReconcileAsync(fixture.Settings, fixture.Direct, CancellationToken.None));
                Assert.Equal(0, calls);
            }
        }

        [Fact]
        public async Task RefusesToReportSuccessWhenEmbyDoesNotApplyOrChangesIdentity()
        {
            using (var fixture = new Fixture())
            {
                var direct = fixture.Add("Direct", "7", fixture.Direct, "Immich direct", true);
                var renamer = fixture.Renamer((_, name, __) =>
                {
                    direct.Name = name;
                    direct.ItemId = "10";
                    return Task.CompletedTask;
                });
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    renamer.ReconcileAsync(fixture.Settings, fixture.Direct, CancellationToken.None));
                Assert.Contains("did not confirm", error.Message);
                Assert.Equal("7", Assert.Single(fixture.Receipts.Read()).ItemId);
            }
        }

        [Fact]
        public async Task ReportsUnexpectedChangeToUserLibraryAccess()
        {
            using (var fixture = new Fixture())
            {
                var direct = fixture.Add("Direct", "7", fixture.Direct, "Immich direct", true);
                var user = new User { InternalId = 12 };
                var policy = new UserPolicy { EnabledFolders = new[] { "7" } };
                var users = Stub<IUserManager>.Create((method, _) =>
                    method.Name == "GetUserList" ? new[] { user } :
                    method.Name == "GetUserPolicy" ? policy : throw new InvalidOperationException(method.Name));
                var renamer = new LibraryRenamer(fixture.Library, fixture.Receipts, (_, name, __) =>
                {
                    direct.Name = name;
                    policy.EnabledFolders = Array.Empty<string>();
                    return Task.CompletedTask;
                }, users);
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    renamer.ReconcileAsync(fixture.Settings, fixture.Direct, CancellationToken.None));
                Assert.Contains("user library access", error.Message);
            }
        }

        [Fact]
        public async Task ApiRefusesToForwardTokenToNonLoopbackHost()
        {
            var host = Stub<MediaBrowser.Controller.IServerApplicationHost>.Create((method, _) =>
                method.Name == "GetLocalApiUrl" ? "https://example.com/emby" : throw new InvalidOperationException(method.Name));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                LibraryRenamer.RenameViaEmbyAsync(host, "administrator-token", "7", "New", CancellationToken.None));
        }

        [Fact]
        public async Task ApiUsesDocumentedIdBasedRenameAndReportsHttpFailure()
        {
            var host = Stub<MediaBrowser.Controller.IServerApplicationHost>.Create((method, _) =>
                method.Name == "GetLocalApiUrl" ? "http://127.0.0.1:8096/emby" : throw new InvalidOperationException(method.Name));
            var called = false;
            using (var handler = new Handler(async request =>
            {
                called = true;
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("/emby/Library/VirtualFolders/Name", request.RequestUri.AbsolutePath);
                Assert.Equal("administrator-token", Assert.Single(request.Headers.GetValues("X-Emby-Token")));
                using (var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync()))
                {
                    Assert.Equal("7", body.RootElement.GetProperty("Id").GetString());
                    Assert.Equal("New", body.RootElement.GetProperty("NewName").GetString());
                }
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }))
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    LibraryRenamer.RenameViaEmbyAsync(host, "administrator-token", "7", "New", CancellationToken.None, handler));
                Assert.Contains("HTTP 403", error.Message);
                Assert.DoesNotContain("administrator-token", error.Message);
                Assert.True(called);
            }
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> send;
            internal Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) => this.send = send;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
        }

        private sealed class Fixture : IDisposable
        {
            internal string Root { get; } = Path.Combine(Environment.CurrentDirectory, "library-rename-test-" + Guid.NewGuid().ToString("N"));
            internal string Direct => Path.Combine(Root, "direct", "albums");
            internal string Export => Path.Combine(Root, "export", "albums");
            internal List<VirtualFolderInfo> Folders { get; } = new List<VirtualFolderInfo>();
            internal CreatedLibraries Receipts { get; }
            internal ImmichConfiguration Settings => new ImmichConfiguration
            { DirectLibraryName = "Family direct", ExportLibraryName = "Family export", OutputRoot = Path.Combine(Root, "export") };
            internal ILibraryManager Library { get; }
            internal Fixture()
            {
                Directory.CreateDirectory(Root);
                Receipts = new CreatedLibraries(Path.Combine(Root, "ownership.json"));
                Library = Stub<ILibraryManager>.Create((method, _) =>
                    method.Name == "GetVirtualFolders" ? Folders : throw new InvalidOperationException(method.Name));
            }
            internal VirtualFolderInfo Add(string kind, string id, string path, string name, bool owned)
            {
                var folder = new VirtualFolderInfo { ItemId = id, Name = name, Locations = new[] { path },
                    LibraryOptions = new LibraryOptions { EnablePhotos = true, CollapseSingleItemFolders = false } };
                Folders.Add(folder);
                if (owned) Receipts.Record(kind, folder, path);
                return folder;
            }
            internal LibraryRenamer Renamer(Func<string, string, CancellationToken, Task> rename) =>
                new LibraryRenamer(Library, Receipts, rename);
            public void Dispose() => Directory.Delete(Root, true);
        }
    }
}
