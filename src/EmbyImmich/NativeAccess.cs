using System;
using System.Globalization;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;

namespace EmbyImmich
{
    internal static class NativeAccess
    {
        internal static void RequireRestrictedChannel(IUserManager users, ILibraryManager library)
        {
            var channels = library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Channel" }, Recursive = true
            }).Where(item => string.Equals(item.Name, "Immich direct", StringComparison.Ordinal)).ToArray();
            var ids = channels.SelectMany(item => new[]
            {
                item.Id.ToString("N"), item.Id.ToString("D"), item.InternalId.ToString(CultureInfo.InvariantCulture)
            }).ToArray();
            foreach (var user in users.GetUserList(new UserQuery()))
                RequireRestrictedPolicy(users.GetUserPolicy(user), ids);
        }

        internal static void RequireRestrictedPolicy(UserPolicy policy, string[] channelIds)
        {
            if (policy == null) throw new UnauthorizedAccessException("An Emby user policy is unavailable.");
            if (policy.IsDisabled || policy.IsAdministrator) return;
            var enabled = policy.EnabledChannels ?? Array.Empty<string>();
            if (policy.EnableAllChannels || (channelIds.Length == 0 && enabled.Length != 0) ||
                enabled.Any(id => channelIds.Contains(id, StringComparer.OrdinalIgnoreCase)))
                throw new UnauthorizedAccessException("Restrict Immich direct to administrators in every non-administrator user's Emby channel permissions before enabling native serving.");
        }
    }
}
