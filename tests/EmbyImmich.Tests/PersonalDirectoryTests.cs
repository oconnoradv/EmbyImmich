using System;
using System.IO;
using System.Linq;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class PersonalDirectoryTests
    {
        private static readonly Guid First = Guid.Parse("11111111-1111-4111-8111-111111111111");
        private static readonly Guid Second = Guid.Parse("22222222-2222-4222-8222-222222222222");
        [Fact]
        public void CreatesDistinctStableDirectoriesWithoutChangingExistingContent()
        {
            var root = Path.Combine(Path.GetTempPath(), "emby-personal-dirs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new PersonalAccountStore(Path.Combine(root, "state", "settings.json"));
                var baseDirectory = Path.Combine(root, "base");
                Directory.CreateDirectory(baseDirectory);
                store.PrepareDirectory(First, "../Alice", baseDirectory, null);
                store.PrepareDirectory(Second, "../Alice", baseDirectory, null);
                var first = store.Read().Directories[First];
                var second = store.Read().Directories[Second];
                Assert.NotEqual(first.Name, second.Name);
                Assert.DoesNotContain("..", first.Name);
                var data = Path.Combine(baseDirectory, first.Name, "keep.txt");
                File.WriteAllText(data, "unmanaged");
                store.PrepareDirectory(First, "Renamed", baseDirectory, null);
                Assert.Equal(first.Name, store.Read().Directories[First].Name);
                Assert.Equal("unmanaged", File.ReadAllText(data));
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void ExistingUnmanagedAndChangedMarkersAreNeverAdoptedOrDeleted()
        {
            var root = Path.Combine(Path.GetTempPath(), "emby-personal-dirs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var name = PersonalDirectories.DirectoryName(First, "Alice");
                var existing = Path.Combine(root, name);
                Directory.CreateDirectory(existing);
                var original = Path.Combine(existing, "keep.txt");
                File.WriteAllText(original, "unmanaged");
                Assert.Throws<IOException>(() => PersonalDirectories.Prepare(First, "Alice", root, null, null));
                Assert.Equal("unmanaged", File.ReadAllText(original));
                Directory.Move(existing, Path.Combine(root, "retained"));
                var prepared = PersonalDirectories.Prepare(First, "Alice", root, null, null);
                var marker = Directory.GetFiles(Path.Combine(root, prepared.Name)).Single();
                File.WriteAllText(marker, "changed");
                Assert.Throws<IOException>(() => PersonalDirectories.Prepare(First, "Alice", root, null, prepared));
                Assert.Equal("changed", File.ReadAllText(marker));
                Assert.Equal("unmanaged", File.ReadAllText(Path.Combine(root, "retained", "keep.txt")));
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void ResetRemovesEmptyPreparedDirectoriesAndRetainsRecoverableOwnership()
        {
            var root = Path.Combine(Path.GetTempPath(), "emby-personal-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var path = Path.Combine(root, "state", "settings.json");
                var store = new PersonalAccountStore(path);
                store.PrepareDirectory(First, "Alice", root, null);
                var before = store.Read().Directories[First];
                store.Reset();
                Assert.False(Directory.Exists(Path.Combine(root, before.Name)));
                Assert.False(File.Exists(path));
                var restarted = new PersonalAccountStore(path);
                restarted.PrepareDirectory(First, "Renamed", root, null);
                Assert.Equal(before.Name, restarted.Read().Directories[First].Name);
                Assert.NotEqual(before.Marker, restarted.Read().Directories[First].Marker);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void ChangedOwnershipIsRetainedAndReportedWithoutBlockingSettingsReset()
        {
            var root = Path.Combine(Path.GetTempPath(), "emby-personal-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var path = Path.Combine(root, "state", "settings.json");
                var store = new PersonalAccountStore(path);
                store.PrepareDirectory(First, "Alice", root, null);
                var directory = Path.Combine(root, store.Read().Directories[First].Name);
                var marker = Path.Combine(directory, ".embyimmich-personal-owner");
                File.WriteAllText(marker, "changed");
                var file = Path.Combine(directory, "keep.jpg");
                File.WriteAllText(file, "unmanaged");
                Assert.Equal(1, store.Reset());
                Assert.False(File.Exists(path));
                Assert.Equal("changed", File.ReadAllText(marker));
                Assert.Equal("unmanaged", File.ReadAllText(file));
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void BaseCannotOverlapSharedExportOrFilesystemRoot()
        {
            var root = Path.Combine(Path.GetTempPath(), "emby-personal-dirs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var child = Path.Combine(root, "shared");
                Directory.CreateDirectory(child);
                Assert.Throws<ArgumentException>(() => PersonalDirectories.ValidateBase(root, child));
                Assert.Throws<ArgumentException>(() => PersonalDirectories.ValidateBase(child, root));
                Assert.Throws<ArgumentException>(() => PersonalDirectories.ValidateBase(Path.GetPathRoot(root), null));
                Assert.Null(PersonalDirectories.ValidateBase(null, child));
                var missing = Path.Combine(root, "unmounted");
                PersonalDirectories.ValidateSeparation(missing, child);
                Assert.Throws<ArgumentException>(() => PersonalDirectories.ValidateSeparation(missing, Path.Combine(missing, "export")));
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void FactoryResetPreservesOnlyDirectoryOwnershipAndAllowsReuseAfterRename()
        {
            var root = Path.Combine(Path.GetTempPath(), "emby-personal-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var path = Path.Combine(root, "state", "settings.json");
                var store = new PersonalAccountStore(path);
                store.PrepareDirectory(First, "Alice", root, null);
                store.SaveAccount(First, new PersonalAccount { ApiKey = "private-key", ServerUrl = "https://private.example" });
                store.SavePolicy(new PersonalPolicy { ExportBaseDirectory = root, Enabled = true, AcknowledgedImageExposure = true });
                var before = store.Read().Directories[First];
                var file = Path.Combine(root, before.Name, "keep.jpg");
                File.WriteAllText(file, "unmanaged");
                store.Reset();
                Assert.False(File.Exists(path));
                Assert.DoesNotContain("private-key", File.ReadAllText(path + ".directories.json"));
                Assert.DoesNotContain("private.example", File.ReadAllText(path + ".directories.json"));
                store = new PersonalAccountStore(path);
                Assert.Empty(store.Read().Accounts);
                Assert.False(store.Read().Policy.Enabled);
                Assert.Null(store.Read().Policy.ExportBaseDirectory);
                store.PrepareDirectory(First, "Renamed", root, null);
                Assert.Equal(before.Name, store.Read().Directories[First].Name);
                Assert.Equal("unmanaged", File.ReadAllText(file));
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void LibraryResetClearsActiveBaseButRetainsKeysAndDirectoryOwnership()
        {
            var root = Path.Combine(Path.GetTempPath(), "emby-personal-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new PersonalAccountStore(Path.Combine(root, "state", "settings.json"));
                store.PrepareDirectory(First, "Alice", root, null);
                store.SaveAccount(First, new PersonalAccount { ApiKey = "private-key", ServerUrl = "https://immich.example" });
                store.SavePolicy(new PersonalPolicy { ExportBaseDirectory = root });
                store.ResetDirectorySelection();
                Assert.Null(store.Read().Policy.ExportBaseDirectory);
                Assert.Equal("private-key", store.Read().Accounts[First].ApiKey);
                Assert.Single(store.Read().Directories);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void RemovedPreparedDirectoryCanBeRecreatedWithoutAdoptingChangedContent()
        {
            var root = Path.Combine(Path.GetTempPath(), "emby-personal-reset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new PersonalAccountStore(Path.Combine(root, "state", "settings.json"));
                store.PrepareDirectory(First, "Alice", root, null);
                var before = store.Read().Directories[First];
                var directory = Path.Combine(root, before.Name);
                File.Delete(Path.Combine(directory, ".embyimmich-personal-owner"));
                Directory.Delete(directory);
                store.PrepareDirectory(First, "Renamed", root, null);
                Assert.Equal(before.Name, store.Read().Directories[First].Name);
                Assert.NotEqual(before.Marker, store.Read().Directories[First].Marker);
                File.Delete(Path.Combine(directory, ".embyimmich-personal-owner"));
                File.WriteAllText(Path.Combine(directory, "keep.jpg"), "unmanaged");
                Assert.Throws<IOException>(() => store.PrepareDirectory(First, "Renamed", root, null));
                Assert.Equal("unmanaged", File.ReadAllText(Path.Combine(directory, "keep.jpg")));
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
