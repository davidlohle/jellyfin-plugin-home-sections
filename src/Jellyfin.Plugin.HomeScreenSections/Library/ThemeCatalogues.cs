using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>
    /// homelab: the theme catalogues, &lt;ThemesDirectory&gt;/&lt;library&gt;.json, written and reviewed in Git. Each is
    /// read once per version of its file, a broken one too, so a mistake is logged once and not on every page.
    /// </summary>
    public sealed class ThemeCatalogues
    {
        private static readonly TimeSpan s_retryUnreadable = TimeSpan.FromMinutes(1);

        private readonly TimeProvider m_time;
        private readonly ILogger<ThemeCatalogues> m_logger;

        // By path. One entry per catalogue file that exists: a library name without a file adds none.
        private readonly ConcurrentDictionary<string, Loaded> m_loaded = new ConcurrentDictionary<string, Loaded>(StringComparer.Ordinal);

        public ThemeCatalogues(TimeProvider time, ILogger<ThemeCatalogues> logger)
        {
            m_time = time;
            m_logger = logger;
        }

        private string? m_unusable; // the directory last reported as unusable; read and written whole

        // Lazy, so that rows asking together read the file, and log its mistakes, once.
        private sealed record Loaded(string Version, long At, Lazy<(ThemeCatalogue? Catalogue, bool Unreadable)> Read);

        /// <summary>A library's catalogue; null, meaning no theme rows, when it has none or the file can't be used.</summary>
        public ThemeCatalogue? Find(string library)
        {
            string? directory = HomeScreenSectionsPlugin.Instance?.Configuration?.ThemesDirectory;
            if (string.IsNullOrEmpty(directory) || library.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }

            if (CatalogueFiles.ProblemWith(directory) is { } problem)
            {
                if (Interlocked.Exchange(ref m_unusable, directory) != directory)
                {
                    m_logger.LogError(problem, "Theme catalogues: {Directory} can't be used, so there are no theme rows until it can", directory);
                }

                return null;
            }

            Volatile.Write(ref m_unusable, null);
            string path = Path.Combine(directory, library + ".json");
            if (CatalogueFiles.VersionOf(path) is not { } version)
            {
                return null;
            }

            // Read again without having changed, it is a file that couldn't be read before: that has been said.
            return m_loaded.AddOrUpdate(path, _ => Load(path, version, isRetry: false), (_, kept) => IsCurrent(kept, version) ? kept : Load(path, version, isRetry: kept.Version == version))
                .Read.Value.Catalogue;
        }

        private Loaded Load(string path, string version, bool isRetry)
            => new Loaded(version, m_time.GetTimestamp(), new Lazy<(ThemeCatalogue?, bool)>(() => Read(path, isRetry)));

        // A file that couldn't be read (not one that made no sense) may be readable in a while without having changed.
        private bool IsCurrent(Loaded kept, string version)
            => kept.Version == version
                && !(kept.Read is { IsValueCreated: true, Value.Unreadable: true } && m_time.GetElapsedTime(kept.At) >= s_retryUnreadable);

        private (ThemeCatalogue? Catalogue, bool Unreadable) Read(string path, bool isRetry)
        {
            try
            {
                ThemeCatalogue catalogue = ThemeCatalogue.Parse(File.ReadAllText(path));
                foreach (string problem in catalogue.Problems)
                {
                    m_logger.LogWarning("Theme catalogue {Path}: {Problem}", path, problem);
                }

                return (catalogue, false);
            }
            catch (JsonException e)
            {
                m_logger.LogWarning(e, "Theme catalogue {Path} isn't usable: no theme rows from it until it changes", path);
                return (null, false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!isRetry)
                {
                    m_logger.LogError(e, "Theme catalogue {Path} can't be read: no theme rows from it until it can", path);
                }

                return (null, true);
            }
        }
    }
}
