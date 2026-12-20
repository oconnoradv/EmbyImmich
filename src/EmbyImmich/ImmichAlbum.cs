using System;

namespace EmbyImmich
{
    public sealed class ImmichAlbum
    {
        public ImmichAlbum(Guid id, string name, int assetCount, Guid? thumbnailAssetId)
        {
            Id = id;
            Name = name;
            AssetCount = assetCount;
            ThumbnailAssetId = thumbnailAssetId;
        }

        public Guid Id { get; }
        public string Name { get; }
        public int AssetCount { get; }
        public Guid? ThumbnailAssetId { get; }
    }
}
