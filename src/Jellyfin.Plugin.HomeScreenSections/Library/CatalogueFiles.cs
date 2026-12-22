using System.Globalization;

namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>
    /// homelab: when a theme catalogue has changed, the one rule for everything that keeps something built from one.
    /// </summary>
    internal static class CatalogueFiles
    {
        // The version of what can't be looked at: a value like another, so that it changes when it can be.
        private const string c_unreadable = "unreadable";

        /// <summary>
        /// The write time and size of the file the path leads to; null when there is none. Mounted from a Kubernetes
        /// ConfigMap, the path is a link to "..data/name.json" and "..data" a link that an update swaps: .NET gives a
        /// link's own write time, which then never changes, so the target is asked instead.
        /// </summary>
        public static string? VersionOf(string path)
        {
            try
            {
                FileInfo file = new FileInfo(path);
                FileInfo target = file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file;
                return target.Exists
                    ? target.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "/" + target.Length.ToString(CultureInfo.InvariantCulture)
                    : null;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null; // gone between two of the calls above: the same as not there
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return c_unreadable; // a loop of links, a directory closed to us: reading it says so (ThemeCatalogues)
            }
        }

        /// <summary>Why a themes directory can't be used; null when it can.</summary>
        public static Exception? ProblemWith(string directory)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    return new DirectoryNotFoundException("There is no such directory: " + directory);
                }

                _ = Directory.EnumerateFiles(directory, "*.json").Any();
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return e;
            }
        }

        /// <summary>What theme shelves are made from besides the library: the day (the weekly draw, the seasons) and the catalogues.</summary>
        public static string VersionToday(string? directory, TimeProvider time)
            => time.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\n" + VersionOfAll(directory);

        /// <summary>
        /// The versions of every catalogue in the directory, as one value; empty when there is no directory. Never throws for
        /// a directory it can't use: a page asks for this too, and is only without themes then.
        /// </summary>
        public static string VersionOfAll(string? directory)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                return string.Empty;
            }

            try
            {
                return string.Join('\n', Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal).Select(f => Path.GetFileName(f) + "=" + VersionOf(f)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return c_unreadable;
            }
        }
    }
}
