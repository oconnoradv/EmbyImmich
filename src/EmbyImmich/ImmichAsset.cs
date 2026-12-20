using System;

namespace EmbyImmich
{
    public sealed class ImmichAsset
    {
        public Guid Id { get; set; }
        public string Type { get; set; }
        public string OriginalFileName { get; set; }
        public string Checksum { get; set; }
        public string UpdatedAt { get; set; }
    }
}
