using System;
using System.IO;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class ExportPathsTests
    {
        private static readonly Guid Album = Guid.Parse("a1111111-1111-4111-8111-111111111111");

        [Theory]
        [InlineData("../bad\\name:*?", ".._bad_name___")]
        [InlineData("  ... ", "Album")]
        [InlineData("A\u0001B", "A_B")]
        [InlineData("Holiday \ud83c\udf34", "Holiday \ud83c\udf34")]
        public void AlbumNamesRemainSafeSingleDirectoryNames(string name, string expected)
        {
            var actual = ExportPaths.GetAlbumDirectory(new ImmichAlbum(Album, name, 0, null));
            Assert.Equal(expected + " - " + Album, actual);
            Assert.Equal(actual, Path.GetFileName(actual));
        }

        [Fact]
        public void LongAlbumNamesAreBounded()
        {
            var actual = ExportPaths.GetAlbumDirectory(new ImmichAlbum(Album, new string('a', 500), 0, null));
            Assert.Equal(new string('a', 48) + " - " + Album, actual);
        }

        [Fact]
        public void UnsupportedExtensionsAndInvalidAlbumSelectionsAreRejected()
        {
            Assert.Throws<InvalidDataException>(() =>
                ExportPaths.GetExtension(new ImmichAsset { Type = "IMAGE", OriginalFileName = "malicious.exe" }));
            Assert.Throws<ArgumentException>(() => ImmichService.ParseAlbumIds(Album + "," + Album));
            Assert.Throws<ArgumentException>(() => ImmichService.ParseAlbumIds("not-an-id"));
            Assert.Equal(Album, Assert.Single(ImmichService.ParseAlbumIds(" " + Album + " ")));
        }
    }
}
