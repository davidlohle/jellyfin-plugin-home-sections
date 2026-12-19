using System.Collections.Concurrent;
using System.Globalization;
using Jellyfin.Plugin.HomeScreenSections.Library;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    /// <summary>
    /// homelab: each row's answer, kept for a viewer and a page (the user, 2026-12-19: rows took 300-600 ms on every
    /// visit). Answers are not dropped to make someone wait: an out-of-date answer is served and rebuilt behind it,
    /// one row at a time on a single background worker.
    /// <list type="bullet">
    /// <item>A viewer's watching (stopped or finished playback, marking watched) drops their Continue Watching, Next Up
    /// and Watch Again at once (the next visit builds them, as people land on home straight from the player), and
    /// rebuilds their other rows once they've been quiet for 5 seconds (a season marked at once is one rebuild).</item>
    /// <item>Items added, removed or updated rebuild the rows that read the library once it has been quiet for
    /// 2 minutes, or every 10 minutes while it never is (a season downloading is one rebuild, not one per episode).
    /// Theme shelves aren't among them: they change with their catalogue file and the day.</item>
    /// <item>A row older than its age limit (10 minutes; theme shelves 6 hours) is rebuilt after its next read has
    /// been served the old answer: the net for what the events miss (the Trending list, late artwork).</item>
    /// <item>Rows nobody has read in 7 days are dropped instead of rebuilt.</item>
    /// </list>
    /// </summary>
    public class SectionResultCache : IDisposable
    {
        private static readonly TimeSpan s_maxAge = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan s_catalogueMaxAge = TimeSpan.FromHours(6);
        private static readonly TimeSpan s_userQuiet = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan s_unreadFor = TimeSpan.FromDays(7);

        // Rows whose contents come from a catalogue, not from what the library gained: not rebuilt on library changes.
        private static readonly HashSet<string> s_catalogueRows = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Theme" };

        // Rows that must be exact as soon as the viewer has watched something: dropped, not rebuilt behind.
        private static readonly HashSet<string> s_watchingRows = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ContinueWatchingNextUp", "ContinueWatching", "NextUp", "WatchAgain"
        };

        // The saves that change what a row shows. PlaybackStart and PlaybackProgress fire every few seconds while
        // someone watches; stopping playback saves as PlaybackFinished, which is when Continue Watching moves.
        private static readonly HashSet<UserDataSaveReason> s_userReasons = new HashSet<UserDataSaveReason>
        {
            UserDataSaveReason.PlaybackFinished,
            UserDataSaveReason.TogglePlayed,
            UserDataSaveReason.Import,
            UserDataSaveReason.UpdateUserData
        };

        private sealed class Entry
        {
            public required Guid UserId { get; init; }
            public required string Section { get; init; }
            public required string? Page { get; init; }
            public required Func<QueryResult<BaseItemDto>> Compute { get; init; }
            public required string Version { get; set; }
            public required QueryResult<BaseItemDto> Result { get; set; }
            public DateTime At { get; set; }
            public DateTime LastRead { get; set; }
            public volatile bool Stale;
        }

        private readonly ConcurrentDictionary<string, Entry> m_entries = new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> m_queued = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> m_queue = new ConcurrentQueue<string>();
        private readonly SemaphoreSlim m_work = new SemaphoreSlim(0);
        private readonly ConcurrentDictionary<Guid, DateTime> m_userChanged = new ConcurrentDictionary<Guid, DateTime>();
        private readonly LibraryChanges m_library = new LibraryChanges(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10));
        private readonly Timer m_tick;
        private readonly CancellationTokenSource m_stop = new CancellationTokenSource();
        private readonly ILogger<SectionResultCache> m_logger;

        public SectionResultCache(IUserDataManager userDataManager, ILibraryManager libraryManager, ILogger<SectionResultCache> logger)
        {
            m_logger = logger;
            userDataManager.UserDataSaved += (_, e) =>
            {
                if (s_userReasons.Contains(e.SaveReason))
                {
                    foreach (KeyValuePair<string, Entry> pair in m_entries.Where(x => x.Value.UserId == e.UserId && s_watchingRows.Contains(x.Value.Section)))
                    {
                        m_entries.TryRemove(pair.Key, out Entry? _dropped);
                    }

                    m_userChanged[e.UserId] = DateTime.UtcNow;
                }
            };
            libraryManager.ItemAdded += (_, _) => m_library.Changed(DateTime.UtcNow);
            libraryManager.ItemRemoved += (_, _) => m_library.Changed(DateTime.UtcNow);
            libraryManager.ItemUpdated += (_, _) => m_library.Changed(DateTime.UtcNow);
            if (HomeScreenSectionsPlugin.Instance is { } plugin)
            {
                // Rows, pages and their settings can all change with the configuration: start over.
                plugin.ConfigurationChanged += (_, _) => m_entries.Clear();
            }

            m_tick = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            _ = Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        }

        /// <summary>The cache key of a row for a viewer, on the page being built.</summary>
        public static string Key(Guid userId, string sectionType, string? additionalData, IQueryCollection? query)
        {
            // The request's other parameters are part of the key, with dates cut to the day: the web client sends
            // Next Up's cutoff as "now minus N days", a new value every time.
            IEnumerable<string> rest = (query ?? new QueryCollection())
                .Where(q => !string.Equals(q.Key, "userId", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(q.Key, "additionalData", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(q.Key, "library", StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrEmpty(q.Value.ToString()))
                .OrderBy(q => q.Key, StringComparer.OrdinalIgnoreCase)
                .Select(q => q.Key.ToLowerInvariant() + "=" + Normalise(q.Value.ToString()));
            return string.Join('|', new[] { userId.ToString("N"), PageContext.Library ?? string.Empty, sectionType, additionalData ?? string.Empty }.Concat(rest));
        }

        /// <summary>
        /// The row's answer: the kept one if there is one (rebuilt behind it when out of date), otherwise computed now.
        /// <paramref name="compute"/> is kept to rebuild the row later, outside any request: it must not read the request.
        /// </summary>
        public QueryResult<BaseItemDto> GetOrCompute(Guid userId, string sectionType, string key, Func<QueryResult<BaseItemDto>> compute)
        {
            DateTime now = DateTime.UtcNow;
            string version = VersionOf(sectionType);
            if (m_entries.TryGetValue(key, out Entry? entry) && entry.Version == version)
            {
                entry.LastRead = now;
                if (entry.Stale || now - entry.At >= MaxAge(sectionType))
                {
                    Enqueue(key);
                }

                return entry.Result;
            }

            QueryResult<BaseItemDto> result = compute();
            m_entries[key] = new Entry
            {
                UserId = userId,
                Section = sectionType,
                Page = PageContext.Library,
                Compute = compute,
                Version = version,
                Result = result,
                At = now,
                LastRead = now
            };
            return result;
        }

        public void Dispose()
        {
            m_stop.Cancel();
            m_tick.Dispose();
        }

        private void Tick()
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                foreach (KeyValuePair<Guid, DateTime> user in m_userChanged)
                {
                    if (now - user.Value >= s_userQuiet && m_userChanged.TryRemove(user))
                    {
                        Rebuild(e => e.UserId == user.Key, "a viewer's watching");
                    }
                }

                if (m_library.Due(now))
                {
                    Rebuild(e => !s_catalogueRows.Contains(e.Section), "library changes");
                }
            }
            catch (Exception e)
            {
                m_logger.LogWarning(e, "Home Screen Sections: checking the row cache failed");
            }
        }

        // Marks the matching rows out of date and queues them; rows nobody has read in a week are dropped instead.
        private void Rebuild(Func<Entry, bool> match, string why)
        {
            DateTime now = DateTime.UtcNow;
            int queued = 0, dropped = 0;
            foreach (KeyValuePair<string, Entry> pair in m_entries.Where(x => match(x.Value)))
            {
                if (now - pair.Value.LastRead >= s_unreadFor)
                {
                    m_entries.TryRemove(pair.Key, out _);
                    dropped++;
                    continue;
                }

                pair.Value.Stale = true;
                Enqueue(pair.Key);
                queued++;
            }

            m_logger.LogInformation("Home Screen Sections: rebuilding {Rows} rows after {Why} ({Dropped} unread rows dropped)", queued, why, dropped);
        }

        private void Enqueue(string key)
        {
            if (m_queued.TryAdd(key, 0))
            {
                m_queue.Enqueue(key);
                m_work.Release();
            }
        }

        private async Task Work()
        {
            int rebuilt = 0;
            System.Diagnostics.Stopwatch batch = new System.Diagnostics.Stopwatch();
            while (!m_stop.IsCancellationRequested)
            {
                if (rebuilt > 0 && m_queue.IsEmpty)
                {
                    m_logger.LogInformation("Home Screen Sections: rebuilt {Rows} rows in {Seconds:0.0} s", rebuilt, batch.Elapsed.TotalSeconds);
                    rebuilt = 0;
                }

                try
                {
                    await m_work.WaitAsync(m_stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (!m_queue.TryDequeue(out string? key))
                {
                    continue;
                }

                m_queued.TryRemove(key, out _);
                if (rebuilt == 0)
                {
                    batch.Restart();
                }

                if (!m_entries.TryGetValue(key, out Entry? entry))
                {
                    continue;
                }

                try
                {
                    // Clear the mark first: a change that lands while this runs marks it and queues it again.
                    entry.Stale = false;
                    DateTime started = DateTime.UtcNow;
                    string version = VersionOf(entry.Section);
                    QueryResult<BaseItemDto> result;
                    using (PageContext.Enter(entry.Page))
                    {
                        result = entry.Compute();
                    }

                    entry.Result = result;
                    entry.Version = version;
                    entry.At = started;
                    rebuilt++;
                }
                catch (Exception e)
                {
                    // Keep serving the old answer; the next read or change tries again.
                    m_logger.LogWarning(e, "Home Screen Sections: rebuilding {Section} failed", entry.Section);
                }
            }
        }

        private static TimeSpan MaxAge(string sectionType) => s_catalogueRows.Contains(sectionType) ? s_catalogueMaxAge : s_maxAge;

        // What a theme shelf was built from besides the library: the day (the weekly draw, the seasonal windows) and
        // the catalogue files. A shelf whose version differs is computed afresh on its read.
        private static string VersionOf(string sectionType)
        {
            if (!s_catalogueRows.Contains(sectionType))
            {
                return string.Empty;
            }

            string day = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string? dir = HomeScreenSectionsPlugin.Instance?.Configuration?.ThemesDirectory;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return day;
            }

            long written = Directory.EnumerateFiles(dir, "*.json")
                .Select(f => File.GetLastWriteTimeUtc(f).Ticks)
                .DefaultIfEmpty(0)
                .Max();
            return day + "/" + written.ToString(CultureInfo.InvariantCulture);
        }

        private static string Normalise(string value)
            => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime d)
                ? d.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : value;
    }

    /// <summary>
    /// homelab: when a burst of library changes has settled: after <c>quiet</c> without a change, or after
    /// <c>maxWait</c> since the burst's first change if it never goes quiet.
    /// </summary>
    public sealed class LibraryChanges
    {
        private readonly TimeSpan m_quiet;
        private readonly TimeSpan m_maxWait;
        private readonly object m_lock = new object();
        private DateTime? m_first;
        private DateTime? m_last;

        public LibraryChanges(TimeSpan quiet, TimeSpan maxWait)
        {
            m_quiet = quiet;
            m_maxWait = maxWait;
        }

        public void Changed(DateTime now)
        {
            lock (m_lock)
            {
                m_first ??= now;
                m_last = now;
            }
        }

        /// <summary>True once per settled burst; the next change starts a new one.</summary>
        public bool Due(DateTime now)
        {
            lock (m_lock)
            {
                if (m_first is not { } first || m_last is not { } last || (now - last < m_quiet && now - first < m_maxWait))
                {
                    return false;
                }

                m_first = null;
                m_last = null;
                return true;
            }
        }
    }
}
