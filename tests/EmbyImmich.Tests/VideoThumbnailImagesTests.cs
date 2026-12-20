using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Users;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class VideoThumbnailImagesTests
    {
        [Theory]
        [InlineData("direct")]
        [InlineData("export")]
        [InlineData("converted-export")]
        [InlineData("legacy-playback")]
        public async Task NormalRefreshRegistersMissingPrimaryArtworkWithoutReimportingVideo(string mode)
        {
            using (var fixture = new Fixture())
            {
                var item = fixture.Item;
                string summary;
                string originalPath = null;
                if (mode == "direct") summary = await fixture.FillDirect();
                else
                {
                    var managed = await fixture.Import();
                    var source = Assert.Single(await managed.VideoThumbnailSourcesAsync(new[] { fixture.Album }, false,
                        (_, reason) => throw new Exception(reason), CancellationToken.None)).Key;
                    originalPath = source;
                    if (mode == "converted-export")
                        source = await managed.ConvertManagedVideoAsync(fixture.Album, fixture.Asset,
                            (_, output, __, ___) => { File.WriteAllText(output, "converted"); return Task.CompletedTask; },
                            CancellationToken.None);
                    if (mode == "legacy-playback")
                    {
                        await managed.NormalizeAlbumAsync(fixture.Album,
                            (_, output, __, ___) => { File.WriteAllText(output, "playback"); return Task.CompletedTask; },
                            CancellationToken.None);
                        source = Assert.Single(ManagedExport.PlaybackSources(fixture.Root, true)).Value;
                    }
                    item.Path = source;
                    fixture.Downloads = 0;
                    summary = await fixture.Images.FillExportAsync(managed, fixture.Client, fixture.Root,
                        new[] { fixture.Album }, true, fixture.Owner, () => { }, CancellationToken.None);
                    Assert.Equal(0, fixture.Downloads);
                    if (mode == "converted-export") Assert.False(File.Exists(originalPath));
                    else Assert.Equal("original", File.ReadAllText(originalPath));
                }
                Assert.Contains("1 video thumbnails registered", summary);
                Assert.Contains("0 video thumbnails unavailable", summary);
                Assert.Equal(1, fixture.ThumbnailRequests);
                Assert.Equal(1, fixture.Saves);
                Assert.Equal(1, fixture.ImageUpdates);
                Assert.Equal(2, fixture.PersistedReads);
                Assert.NotSame(item, fixture.PersistedItem);
                Assert.Equal(item.GetImageInfo(ImageType.Primary, 0).Path,
                    fixture.PersistedItem.GetImageInfo(ImageType.Primary, 0).Path);
                Assert.True(File.Exists(item.GetImageInfo(ImageType.Primary, 0).Path));
                Assert.Equal(fixture.Png, File.ReadAllBytes(item.GetImageInfo(ImageType.Primary, 0).Path));
                Assert.IsType<Movie>(item);
                if (mode == "direct") await fixture.FillDirect();
                Assert.Equal(1, fixture.ThumbnailRequests);
                Assert.Equal(1, fixture.Saves);
            }
        }

        [Theory]
        [InlineData("direct", "not-persisted")]
        [InlineData("export", "not-persisted")]
        [InlineData("direct", "persist-error")]
        [InlineData("export", "persist-error")]
        public async Task InMemorySaveIsNotReportedAsRegistrationWithoutPersistedArtwork(string mode, string failure)
        {
            using (var fixture = new Fixture { Failure = failure })
            {
                string summary;
                if (mode == "direct") summary = await fixture.FillDirect();
                else
                {
                    var managed = await fixture.Import();
                    fixture.Item.Path = Assert.Single(await managed.VideoThumbnailSourcesAsync(new[] { fixture.Album },
                        false, (_, reason) => throw new Exception(reason), CancellationToken.None)).Key;
                    summary = await fixture.Images.FillExportAsync(managed, fixture.Client, fixture.Root,
                        new[] { fixture.Album }, false, fixture.Owner, () => { }, CancellationToken.None);
                }
                Assert.NotNull(fixture.Item.GetImageInfo(ImageType.Primary, 0));
                Assert.Null(fixture.PersistedItem.GetImageInfo(ImageType.Primary, 0));
                Assert.Contains("0 video thumbnails registered", summary);
                Assert.Contains("1 video thumbnails unavailable", summary);
                Assert.DoesNotContain("test-secret", summary);
                Assert.Equal(1, fixture.ImageUpdates);
                fixture.Failure = null;
                if (mode == "direct") summary = await fixture.FillDirect();
                else
                {
                    var managed = new ManagedExport(fixture.Client, fixture.Root);
                    summary = await fixture.Images.FillExportAsync(managed, fixture.Client, fixture.Root,
                        new[] { fixture.Album }, false, fixture.Owner, () => { }, CancellationToken.None);
                }
                Assert.Contains("1 existing Primary images preserved", summary);
                Assert.Contains("0 video thumbnails unavailable", summary);
                Assert.NotNull(fixture.PersistedItem.GetImageInfo(ImageType.Primary, 0));
                Assert.Equal(2, fixture.ImageUpdates);
                Assert.Equal(1, fixture.Saves);
                Assert.Equal(1, fixture.ThumbnailRequests);
            }
        }

        [Theory]
        [InlineData("direct", "custom")]
        [InlineData("export", "custom")]
        [InlineData("direct", "concurrent-custom")]
        [InlineData("export", "concurrent-custom")]
        [InlineData("direct", "concurrent-stored-custom")]
        [InlineData("export", "concurrent-stored-custom")]
        [InlineData("direct", "cached-custom")]
        [InlineData("export", "cached-custom")]
        public async Task KeepsExistingOrConcurrentlyAddedPrimaryArtwork(string channel, string mode)
        {
            using (var fixture = new Fixture())
            {
                ManagedExport managed = null;
                if (channel == "export")
                {
                    managed = await fixture.Import();
                    fixture.Item.Path = Assert.Single(await managed.VideoThumbnailSourcesAsync(new[] { fixture.Album },
                        false, (_, reason) => throw new Exception(reason), CancellationToken.None)).Key;
                }
                var custom = Path.Combine(fixture.Root, "custom.jpg");
                File.WriteAllText(custom, "custom");
                void SetStoredCustom()
                {
                    fixture.PersistedItem.InternalId = fixture.Item.InternalId;
                    fixture.PersistedItem.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = custom }, 0);
                }
                void SetCustom()
                {
                    fixture.Item.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = custom }, 0);
                    if (mode != "cached-custom") SetStoredCustom();
                }
                if (mode == "custom" || mode == "cached-custom") SetCustom();
                else if (mode == "concurrent-custom") fixture.OnThumbnail = SetCustom;
                else fixture.OnThumbnail = SetStoredCustom;
                string summary;
                if (channel == "direct") summary = await fixture.FillDirect();
                else
                {
                    summary = await fixture.Images.FillExportAsync(managed, fixture.Client, fixture.Root,
                        new[] { fixture.Album }, false, fixture.Owner, () => { }, CancellationToken.None);
                }
                Assert.Contains("1 existing Primary images preserved", summary);
                Assert.Equal(0, fixture.Saves);
                Assert.Equal(mode == "cached-custom" ? 1 : 0, fixture.ImageUpdates);
                Assert.Equal(mode == "custom" || mode == "cached-custom" ? 0 : 1, fixture.ThumbnailRequests);
                Assert.Equal(custom, (mode == "concurrent-stored-custom" ? fixture.PersistedItem : fixture.Item)
                    .GetImageInfo(ImageType.Primary, 0).Path);
                Assert.Equal(custom, fixture.PersistedItem.GetImageInfo(ImageType.Primary, 0).Path);
                Assert.Equal("custom", File.ReadAllText(custom));
            }
        }

        [Theory]
        [InlineData("403")]
        [InlineData("404")]
        [InlineData("invalid")]
        [InlineData("save-error")]
        [InlineData("save-invalid")]
        [InlineData("not-registered")]
        public async Task ThumbnailFailureIsReportedAndRetriedWithoutBlockingPlayableVideo(string failure)
        {
            using (var fixture = new Fixture { Failure = failure })
            {
                var path = fixture.Item.Path;
                var summary = await fixture.FillDirect();
                Assert.Contains("1 video thumbnails unavailable", summary);
                Assert.Contains("refresh retries missing artwork", summary);
                Assert.Contains(fixture.Asset.ToString("D"), summary);
                Assert.DoesNotContain("test-secret", summary);
                Assert.DoesNotContain("http", summary);
                Assert.Equal(path, fixture.Item.Path);
                Assert.Null(fixture.Item.GetImageInfo(ImageType.Primary, 0));
                fixture.Failure = null;
                summary = await fixture.FillDirect();
                Assert.Contains("1 video thumbnails registered", summary);
            }
        }

        [Theory]
        [InlineData("owner")]
        [InlineData("settings")]
        [InlineData("membership")]
        [InlineData("cancel")]
        public async Task RechecksAuthorizationAndCancellationBeforeCaching(string change)
        {
            using (var fixture = new Fixture())
            using (var cancellation = new CancellationTokenSource())
            {
                fixture.OnThumbnail = () =>
                {
                    if (change == "settings") fixture.Settings.ApiKey = "changed";
                    if (change == "owner") fixture.Policy.IsDisabled = true;
                    if (change == "membership") fixture.Member = false;
                    if (change == "cancel") cancellation.Cancel();
                };
                if (change == "cancel")
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.FillDirect(cancellation.Token));
                else await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.FillDirect());
                Assert.Equal(0, fixture.Saves);
                Assert.Null(fixture.Item.GetImageInfo(ImageType.Primary, 0));
            }
        }

        [Theory]
        [InlineData("direct")]
        [InlineData("export")]
        public async Task PersistedArtworkReuseRequiresCurrentAlbumMembership(string channel)
        {
            using (var fixture = new Fixture())
            {
                ManagedExport managed = null;
                if (channel == "export")
                {
                    managed = await fixture.Import();
                    fixture.Item.Path = Assert.Single(await managed.VideoThumbnailSourcesAsync(new[] { fixture.Album },
                        false, (_, reason) => throw new Exception(reason), CancellationToken.None)).Key;
                }
                var custom = Path.Combine(fixture.Root, "custom.jpg");
                File.WriteAllText(custom, "custom");
                fixture.Item.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = custom }, 0);
                fixture.PersistedItem.InternalId = fixture.Item.InternalId;
                fixture.PersistedItem.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = custom }, 0);
                if (channel == "export") fixture.OnVideoList = () => fixture.Member = false;
                else fixture.Member = false;
                if (channel == "direct")
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.FillDirect());
                else
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Images.FillExportAsync(
                        managed, fixture.Client, fixture.Root, new[] { fixture.Album }, false, fixture.Owner,
                        () => { }, CancellationToken.None));
                Assert.Equal(0, fixture.Saves);
                Assert.Equal(0, fixture.ImageUpdates);
                Assert.Equal(0, fixture.ThumbnailRequests);
                Assert.Equal("custom", File.ReadAllText(custom));
            }
        }

        [Fact]
        public async Task ExportArtworkNeverTouchesModifiedOrUnmanagedVideoFiles()
        {
            using (var fixture = new Fixture())
            {
                var managed = await fixture.Import();
                var source = Assert.Single(await managed.VideoThumbnailSourcesAsync(new[] { fixture.Album }, false,
                    (_, reason) => throw new Exception(reason), CancellationToken.None)).Key;
                fixture.Item.Path = source;
                File.WriteAllText(source, "custom video edit");
                var unrelated = new Movie { Path = Path.Combine(Path.GetDirectoryName(source), "unmanaged.mp4") };
                File.WriteAllText(unrelated.Path, "unmanaged");
                fixture.ExtraItem = unrelated;
                var summary = await fixture.Images.FillExportAsync(managed, fixture.Client, fixture.Root,
                    new[] { fixture.Album }, false, fixture.Owner, () => { }, CancellationToken.None);
                Assert.Contains("locally modified", summary);
                Assert.Equal(0, fixture.ThumbnailRequests);
                Assert.Equal(0, fixture.Saves);
                Assert.Null(unrelated.GetImageInfo(ImageType.Primary, 0));
                Assert.Equal("custom video edit", File.ReadAllText(source));
                Assert.Equal("unmanaged", File.ReadAllText(unrelated.Path));
            }
        }

        private sealed class Fixture : IDisposable
        {
            internal string Root { get; } = Path.Combine(Environment.CurrentDirectory, ".thumbnail-" + Guid.NewGuid().ToString("N"));
            internal Guid Album { get; } = Guid.NewGuid();
            internal Guid Asset { get; } = Guid.NewGuid();
            internal Movie Item { get; }
            internal Movie ExtraItem { get; set; }
            internal User Owner { get; } = new User { InternalId = 42 };
            internal UserPolicy Policy { get; } = new UserPolicy { IsAdministrator = true, EnableMediaPlayback = true };
            internal ImmichConfiguration Settings { get; }
            internal ImmichClient Client { get; }
            internal VideoThumbnailImages Images { get; }
            internal ILibraryManager Library { get; }
            internal IUserManager Users { get; }
            internal byte[] Png { get; }
            internal int Saves, ThumbnailRequests, Downloads, ImageUpdates, PersistedReads;
            internal Movie PersistedItem { get; private set; } = new Movie();
            internal Action OnThumbnail { get; set; }
            internal Action OnVideoList { get; set; }
            internal string Failure { get; set; }
            internal bool Member { get; set; } = true;

            internal Fixture()
            {
                Directory.CreateDirectory(Root);
                using (var stream = typeof(Plugin).Assembly.GetManifestResourceStream("EmbyImmich.Resources.DirectLibrary.png"))
                using (var bytes = new MemoryStream()) { stream.CopyTo(bytes); Png = bytes.ToArray(); }
                Settings = new ImmichConfiguration { ServerUrl = "https://immich.example", ApiKey = "test-secret",
                    EnableNativeDirect = true, DirectAlbumIds = Album.ToString("D") };
                var albumsPath = Path.Combine(Root, "albums");
                var physical = new Folder { Id = Guid.NewGuid(), Path = albumsPath };
                var parent = new Folder { InternalId = 10, Path = Path.Combine(albumsPath, Album.ToString("D")) };
                Item = new Movie { Id = Guid.NewGuid(), InternalId = 11, ParentId = 10,
                    Path = DirectMediaReferences.GetMediaUrl(new Uri("http://localhost:8096"), Album, Asset, ".mov",
                        DirectMediaReferences.Issue(Settings, 42, Album, Asset)) };
                var options = new LibraryOptions();
                Library = Stub<ILibraryManager>.Create((method, arguments) =>
                {
                    if (method.Name == "GetLibraryOptions") return options;
                    if (method.Name == "UpdateImages")
                    {
                        Assert.Same(Item, arguments[0]);
                        ImageUpdates++;
                        if (Failure == "persist-error") throw new IOException("private/path test-secret");
                        PersistedItem = new Movie { Id = Item.Id, InternalId = Item.InternalId, Path = Item.Path };
                        var image = Item.GetImageInfo(ImageType.Primary, 0);
                        if (Failure != "not-persisted" && image != null)
                            PersistedItem.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = image.Path }, 0);
                        return null;
                    }
                    if (method.Name == "GetNewItemId") return (Type)arguments[1] == typeof(Folder) ? physical.Id : Item.Id;
                    if (method.Name == "GetItemById")
                        return arguments[0] is Guid id ? (id == physical.Id ? (BaseItem)physical : Item) : parent;
                    if (method.Name == "GetItemList")
                    {
                        var query = Assert.IsType<InternalItemsQuery>(arguments[0]);
                        if (query.ItemIds?.Length > 0)
                        {
                            Assert.Equal(new[] { Item.InternalId }, query.ItemIds);
                            Assert.False(query.GroupByPresentationUniqueKey);
                            PersistedReads++;
                            return new BaseItem[] { PersistedItem };
                        }
                        Assert.Same(Owner, query.User);
                        Assert.True(query.Recursive);
                        OnVideoList?.Invoke();
                        return ExtraItem == null ? new BaseItem[] { Item } : new BaseItem[] { Item, ExtraItem };
                    }
                    if (method.Name == "GetVirtualFolders") return new List<VirtualFolderInfo>
                        { new VirtualFolderInfo { Name = DirectCatalog.LibraryName, ItemId = "10", Locations = new[] { albumsPath } } };
                    throw new InvalidOperationException(method.Name);
                });
                Users = Stub<IUserManager>.Create((method, _) =>
                    method.Name == "GetUserById" ? Owner : method.Name == "GetUserPolicy" ? Policy :
                    method.Name == "GetUserList" ? Array.Empty<User>() : throw new InvalidOperationException(method.Name));
                var providers = Stub<IProviderManager>.Create((method, arguments) =>
                {
                    Assert.Equal("SaveImage", method.Name);
                    Assert.Same(Item, arguments[0]); Assert.Same(options, arguments[1]);
                    Assert.Equal(ImageType.Primary, arguments[4]); Assert.Empty((long[])arguments[6]);
                    Assert.True((bool)arguments[8]); Assert.NotNull(arguments[7]);
                    Saves++;
                    if (Failure == "save-error") throw new IOException("private/path test-secret");
                    if (Failure == "save-invalid") throw new ArgumentException("private/path test-secret");
                    if (Failure != "not-registered")
                    {
                        var cache = Path.Combine(Root, "cached.png");
                        using (var output = File.Create(cache)) ((Stream)arguments[2]).CopyTo(output);
                        Item.SetImage(new ItemImageInfo { Type = ImageType.Primary, Path = cache }, 0);
                    }
                    return Task.CompletedTask;
                });
                Images = new VideoThumbnailImages(Library, providers, Stub<IFileSystem>.Create((_, __) => null));
                Client = new ImmichClient(new Uri(Settings.ServerUrl), Settings.ApiKey, false, new Handler(request =>
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.DoesNotContain("test-secret", request.RequestUri.ToString());
                    Assert.Equal("test-secret", Assert.Single(request.Headers.GetValues("x-api-key")));
                    var path = request.RequestUri.AbsolutePath;
                    if (path == "/api/albums") return Json("[{\"id\":\"" + Album +
                        "\",\"albumName\":\"Videos\",\"assetCount\":" + (Member ? 1 : 0) + "}]");
                    if (path == "/api/albums/" + Album) return Json("{\"id\":\"" + Album +
                        "\",\"assetCount\":" + (Member ? 1 : 0) + ",\"assets\":[" +
                        (Member ? "{\"id\":\"" + Asset +
                        "\",\"type\":\"VIDEO\",\"originalFileName\":\"movie.mov\",\"checksum\":\"remote-1\"}" : "") + "]}");
                    if (path.EndsWith("/original")) { Downloads++; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("original") }; }
                    Assert.Equal("/api/assets/" + Asset + "/thumbnail", path);
                    Assert.Equal("?size=preview", request.RequestUri.Query);
                    ThumbnailRequests++; OnThumbnail?.Invoke();
                    var response = new HttpResponseMessage(Failure == "403" ? HttpStatusCode.Forbidden :
                        Failure == "404" ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                    { Content = new ByteArrayContent(Failure == "invalid" ? new byte[] { 123, 125 } : Png) };
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                    return response;
                }));
            }

            internal Task<string> FillDirect(CancellationToken token = default) => Images.FillDirectAsync(Path.Combine(Root, "albums"),
                new DirectAlbumMetadata { Id = Album, Owner = 42, Assets = new List<DirectAssetMetadata>
                    { new DirectAssetMetadata { Id = Asset, Type = "VIDEO" } } }, Client, Users, () => Settings, token);

            internal async Task<ManagedExport> Import()
            {
                var managed = new ManagedExport(Client, Root);
                managed.Initialize(true);
                var preview = await managed.PreviewAsync(new[] { Album }, false, true, CancellationToken.None);
                await managed.ApplyAsync(new[] { Album }, false, true, preview.Snapshot, false, null, CancellationToken.None);
                return managed;
            }
            private static HttpResponseMessage Json(string value) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value) };
            public void Dispose() { Client.Dispose(); Directory.Delete(Root, true); }
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> respond;
            internal Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) => this.respond = respond;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            { token.ThrowIfCancellationRequested(); return Task.FromResult(respond(request)); }
        }
    }
}
