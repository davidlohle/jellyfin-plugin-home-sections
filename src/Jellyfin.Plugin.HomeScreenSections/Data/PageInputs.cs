using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Library;

namespace Jellyfin.Plugin.HomeScreenSections.Data
{
    /// <summary>
    /// homelab: what a page's list of rows was made from. A viewer's kept page is given to them only while this is what it
    /// was, so a saved setting, a change to what they may see, a new theme or a new day shows on the next visit.
    /// </summary>
    /// <param name="Access">The viewer's access (<see cref="ViewerAccess"/>).</param>
    /// <param name="Settings">The plugin's settings: Jellyfin replaces the object on a save, so this compares identities.</param>
    /// <param name="Catalogue">The day and the theme catalogues, on a page with theme shelves; empty on others.</param>
    internal sealed record PageInputs(string Access, PluginConfiguration? Settings, string Catalogue)
    {
        /// <summary>As they are now, for this viewer and the page being asked for (<see cref="PageContext"/>).</summary>
        public static PageInputs Now(User? user, TimeProvider time)
        {
            PluginConfiguration? settings = HomeScreenSectionsPlugin.Instance?.Configuration;
            bool hasThemes = PageContext.Settings(settings).Any(s => s.SectionId == "Theme" && (s.Enabled || s.AllowUserOverride));
            return new PageInputs(
                user == null ? string.Empty : ViewerAccess.Of(user),
                settings,
                hasThemes ? CatalogueFiles.VersionToday(settings?.ThemesDirectory, time) : string.Empty);
        }
    }
}
