using Jellyfin.Plugin.HomeScreenSections.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>
    /// Which page a request builds rows for: the home screen (no page), or a library's own page (homelab: curated
    /// library pages). Sections read their settings by section id from many places; rather than thread a page
    /// through each, the endpoints set it for the request and <see cref="Settings"/> answers with that page's list.
    /// It flows to the tasks and threads the request starts (an <see cref="AsyncLocal{T}"/>).
    /// </summary>
    public static class PageContext
    {
        private static readonly AsyncLocal<string?> s_library = new AsyncLocal<string?>();

        /// <summary>The library page being built, by its library's name; null for the home screen.</summary>
        public static string? Library => s_library.Value;

        /// <summary>Builds rows for this library's page (or home, for null) until the returned scope ends.</summary>
        public static IDisposable Enter(string? library)
        {
            string? previous = s_library.Value;
            s_library.Value = library;
            return new Scope(previous);
        }

        /// <summary>The section settings of the page being built: home's, or the library page's (none if it has no page).</summary>
        public static SectionSettings[] Settings(PluginConfiguration? config)
        {
            if (config == null)
            {
                return Array.Empty<SectionSettings>();
            }

            string? library = Library;
            if (string.IsNullOrEmpty(library))
            {
                return config.SectionSettings ?? Array.Empty<SectionSettings>();
            }

            return FindPage(config, library)?.SectionSettings ?? Array.Empty<SectionSettings>();
        }

        /// <summary>A library's page, by the library's name (case ignored).</summary>
        public static LibraryPage? FindPage(PluginConfiguration? config, string? library)
        {
            if (config?.LibraryPages == null || string.IsNullOrEmpty(library))
            {
                return null;
            }

            return config.LibraryPages.FirstOrDefault(p => string.Equals(p.Library, library, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The libraries a row may draw from: all of them on home; on a library's page, that library alone. Rows
        /// list the libraries and query each, so this one filter keeps a TV page's rows out of the films.
        /// </summary>
        public static IEnumerable<VirtualFolderInfo> ScopedToPage(this IEnumerable<VirtualFolderInfo> folders)
        {
            string? library = Library;
            return string.IsNullOrEmpty(library)
                ? folders
                : folders.Where(f => string.Equals(f.Name, library, StringComparison.OrdinalIgnoreCase));
        }

        private sealed class Scope : IDisposable
        {
            private readonly string? m_previous;

            public Scope(string? previous) => m_previous = previous;

            public void Dispose() => s_library.Value = m_previous;
        }
    }
}
