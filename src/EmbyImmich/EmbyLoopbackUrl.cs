using System;

namespace EmbyImmich
{
    internal static class EmbyLoopbackUrl
    {
        internal static Uri Validate(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                (uri.Scheme != "https" && uri.Scheme != "http") ||
                !uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new ArgumentException("Specify Emby's loopback HTTP(S) URL inside the server container (for example http://127.0.0.1:8096). Include a path only if your server requires it.");
            return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        }
    }
}
