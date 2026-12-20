using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class AlbumDeletionTests
    {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task AlbumDeletionRequiresBothConfirmationsBeforeAccessingSettingsOrLibraries(bool confirm, bool contents)
        {
            var service = new AlbumDeleteService(
                Stub<MediaBrowser.Controller.Library.ILibraryManager>.Create((_, __) => throw new Exception("Must not access libraries")),
                Stub<MediaBrowser.Controller.Configuration.IServerConfigurationManager>.Create((_, __) => throw new Exception("Must not access configuration")),
                Stub<MediaBrowser.Model.IO.IFileSystem>.Create((_, __) => throw new Exception("Must not access files")))
            {
                Request = Stub<MediaBrowser.Model.Services.IRequest>.Create((_, __) => null)
            };
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.Post(new DeleteImmichAlbum { AlbumId = Guid.NewGuid().ToString("D"), Confirm = confirm, ConfirmContents = contents }));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task ExportAlbumDeletionRetainsOtherAlbumsAndRefusesModifiedOrUnmanagedContent(bool modified, bool unmanaged)
        {
            var root = Path.Combine(Path.GetTempPath(), "immich-album-delete-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var manifest = new ManagedExport.Manifest { Version = 2, Root = root, Server = "https://immich.example/api/" };
                var selected = Guid.NewGuid();
                foreach (var id in new[] { selected, Guid.NewGuid() })
                {
                    var record = new ManagedExport.ManagedFile
                    {
                        AlbumId = id, AlbumName = "Album", AssetId = Guid.NewGuid(), Type = "IMAGE", Extension = ".jpg"
                    };
                    var directory = Path.Combine(root, "albums", ExportPaths.GetAlbumDirectory(new ImmichAlbum(id, "Album", 1, null)));
                    Directory.CreateDirectory(directory);
                    var file = Path.Combine(directory, record.AssetId + ".jpg");
                    File.WriteAllText(file, "original");
                    record.Hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
                    if (id != selected)
                    {
                        record.Pending = "replace";
                        record.NextHash = record.Hash;
                        record.TempId = Guid.NewGuid().ToString("N");
                    }
                    if (id == selected && modified) File.WriteAllText(file, "changed");
                    if (id == selected && unmanaged) File.WriteAllText(Path.Combine(directory, "keep.jpg"), "keep");
                    manifest.Files.Add(record);
                }
                var manifestPath = Path.Combine(root, ".embyimmich-manifest.json");
                var before = JsonSerializer.Serialize(manifest);
                File.WriteAllText(manifestPath, before);
                if (modified || unmanaged)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => ManagedExport.DeleteAlbumAsync(root, selected, CancellationToken.None));
                    Assert.Equal(before, File.ReadAllText(manifestPath));
                    Assert.Equal(2, Directory.GetDirectories(Path.Combine(root, "albums")).Length);
                }
                else
                {
                    await ManagedExport.DeleteAlbumAsync(root, selected, CancellationToken.None);
                    var after = JsonSerializer.Deserialize<ManagedExport.Manifest>(File.ReadAllText(manifestPath));
                    Assert.NotEqual(selected, Assert.Single(after.Files).AlbumId);
                    Assert.Equal("replace", Assert.Single(after.Files).Pending);
                    Assert.Single(Directory.GetDirectories(Path.Combine(root, "albums")));
                    await ManagedExport.DeleteAlbumAsync(root, selected, CancellationToken.None);
                    Assert.Single(JsonSerializer.Deserialize<ManagedExport.Manifest>(File.ReadAllText(manifestPath)).Files);
                }
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
