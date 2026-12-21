using System;
using System.Linq;

namespace EmbyImmich
{
    public sealed class ImmichConfiguration
    {
        public string ServerUrl { get; set; }
        public string ApiKey { get; set; }
        public bool AllowInsecureHttp { get; set; }
        public string OutputRoot { get; set; }
        public string AlbumIds { get; set; }
        public string DirectAlbumIds { get; set; }
        public string DisabledAlbumIds { get; set; }
        public System.Collections.Generic.List<ImmichAlbumName> AlbumNames { get; set; } = new System.Collections.Generic.List<ImmichAlbumName>();
        public bool NormalizeExportVideos { get; set; } = true;
        public bool ExportPhotos { get; set; } = true;
        public bool ExportVideos { get; set; } = true;
        public bool DisableAdminPreview { get; set; }
        public bool ShowSetupTools { get; set; }
        public bool EnableNativeDirect { get; set; }
        public string EmbyPublicUrl { get; set; }
        public string DirectLibraryName { get; set; } = ImmichLibraryNames.DefaultDirect;
        public string ExportLibraryName { get; set; } = ImmichLibraryNames.DefaultExport;
        public string ExportRefreshInterval { get; set; } = "Disabled";
        public string ExportRefreshTime { get; set; } = "09:00";
        public int ExportRefreshDay { get; set; } = 1;
        public long ExportScheduleOwner { get; set; }
        public System.DateTimeOffset? ExportScheduleNextAt { get; set; }
        public string ExportScheduleMessage { get; set; }
        public int ImageRiskAcknowledgementVersion { get; set; }
    }
    internal static class ImageRisk
    {
        internal const int CurrentVersion = 1;
        internal static bool IsAcknowledged(ImmichConfiguration settings) =>
            settings != null && settings.ImageRiskAcknowledgementVersion == CurrentVersion;
        internal static void RequireAcknowledgement(ImmichConfiguration settings)
        {
            if (!IsAcknowledged(settings))
                throw new InvalidOperationException("An administrator must acknowledge Emby's cached-image exposure before refreshing.");
        }
    }
    public sealed class ImmichAlbumName
    {
        public System.Guid Id { get; set; }
        public string Name { get; set; }
    }

    internal static class ImmichLibraryNames
    {
        internal const string DefaultDirect = "Immich direct";
        internal const string DefaultExport = "Immich exports";

        internal static string Validate(string value, string setting)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException(setting + " cannot be empty.");
            var name = value.Trim();
            if (name.Length > 100 || name.Any(char.IsControl))
                throw new ArgumentException(setting + " must be 1–100 characters and contain no control characters.");
            return name;
        }
    }
}
