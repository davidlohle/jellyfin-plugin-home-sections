using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>
    /// homelab: what a viewer may see, as one value to compare. An answer built for a viewer is kept with it, and isn't
    /// theirs any more once it differs. Compared on every read rather than cleared on Jellyfin's OnUserUpdated event:
    /// UserManager raises that for UpdatePolicyAsync but not for UpdateUserAsync, which is how other plugins (single
    /// sign-on, at each sign-in) change a user's libraries, nor for a user's own settings.
    /// </summary>
    internal static class ViewerAccess
    {
        /// <summary>
        /// The parental rating limits and every permission and preference, the ones that don't matter here included: a
        /// kind Jellyfin adds is covered without a change, and an unrelated edit only costs building the rows again.
        /// </summary>
        public static string Of(User user)
        {
            StringBuilder all = new StringBuilder();
            all.Append(CultureInfo.InvariantCulture, $"{user.MaxParentalRatingScore}/{user.MaxParentalRatingSubScore}");
            foreach (Permission permission in user.Permissions.OrderBy(p => p.Kind))
            {
                all.Append(CultureInfo.InvariantCulture, $"\n{(int)permission.Kind}={permission.Value}");
            }

            foreach (Preference preference in user.Preferences.OrderBy(p => p.Kind))
            {
                all.Append(CultureInfo.InvariantCulture, $"\n{(int)preference.Kind}:{preference.Value}");
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())));
        }
    }
}
