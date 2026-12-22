using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    /// <summary>
    /// homelab: each row's answer, kept for a viewer and a page, so that a visit doesn't wait for every row's queries.
    /// Nobody is made to wait for a rebuild if the old answer is still theirs: it is served, and rebuilt behind it by
    /// one background worker.
    /// <para>
    /// <b>Key:</b> <see cref="RowKey"/>: the viewer, the page, a registered row, its additional data, and the two query
    /// parameters rows read. <b>Bound:</b> <see cref="c_rowsPerViewer"/> per viewer, the least recently read going first,
    /// and <see cref="s_keptFor"/> since an answer was built.
    /// </para>
    /// <para>
    /// <b>What makes an answer unusable</b> (<see cref="Inputs"/>, read before building and compared on every read, so an
    /// answer that something changed under while it was being built is never taken for a current one): the viewer's
    /// access, the settings, a theme shelf's day and catalogue, and, for the rows that must be exact as people land on
    /// home straight from the player, anything the viewer watched. The next read builds it.
    /// </para>
    /// <para>
    /// <b>What makes it out of date</b> (<see cref="Epochs"/>): the viewer's watching, once they've been quiet for
    /// 5 seconds (a season marked at once is one rebuild); the library's changes, once it has been quiet for 2 minutes, or
    /// every 10 minutes while it never is (a season downloading is one rebuild), except for theme shelves, which don't
    /// change with it; and age, 10 minutes, or 6 hours for theme shelves, for what no event announces. Rows read within
    /// the hour are rebuilt at once; one read later is served and rebuilt behind while it is under an hour old, and built
    /// for the reader after that, so nobody is shown yesterday's library.
    /// </para>
    /// </summary>
    public sealed class SectionResultCache : BackgroundService
    {
        internal const int c_rowsPerViewer = 128;

        private static readonly TimeSpan s_tick = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan s_maxAge = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan s_catalogueMaxAge = TimeSpan.FromHours(6);
        private static readonly TimeSpan s_viewerQuiet = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan s_inUse = TimeSpan.FromHours(1);
        private static readonly TimeSpan s_keptFor = TimeSpan.FromDays(1);

        // Rows whose contents come from a catalogue, not from what the library gained: not rebuilt on library changes.
        private static readonly HashSet<string> s_catalogueRows = new HashSet<string>(StringComparer.Ordinal) { "Theme" };

        // Rows that must be exact as soon as the viewer has watched something.
        private static readonly HashSet<string> s_watchingRows = new HashSet<string>(StringComparer.Ordinal)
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

        private readonly IHomeScreenManager m_homeScreenManager;
        private readonly IUserManager m_userManager;
        private readonly IUserDataManager m_userDataManager;
        private readonly ILibraryManager m_libraryManager;
        private readonly TimeProvider m_time;
        private readonly ILogger<SectionResultCache> m_logger;
        private readonly LibraryChanges m_library;

        // Keys to rebuild. No more of them than kept rows: m_queued lets each in once.
        private readonly Channel<RowKey> m_queue = Channel.CreateUnbounded<RowKey>(new UnboundedChannelOptions { SingleReader = true });

        // Guards everything below. Nothing is called out to while it is held.
        private readonly Lock m_gate = new Lock();
        private readonly Dictionary<Guid, Viewer> m_viewers = new Dictionary<Guid, Viewer>(); // one per account that has asked for a row
        private readonly Dictionary<Flight, Lazy<QueryResult<BaseItemDto>>> m_building = new Dictionary<Flight, Lazy<QueryResult<BaseItemDto>>>();
        private readonly HashSet<RowKey> m_queued = new HashSet<RowKey>();
        private long m_libraryEpoch;
        private long m_order; // goes up with each build, as it reads its inputs: a later one's answer isn't replaced by an earlier one's
        private bool m_listening;

        public SectionResultCache(IHomeScreenManager homeScreenManager, IUserManager userManager, IUserDataManager userDataManager,
            ILibraryManager libraryManager, PerUserComputedStatsCache statistics, TimeProvider time, ILogger<SectionResultCache> logger)
        {
            // Not used here, but it must exist first: both listen to UserDataSaved, handlers run in the order they
            // subscribed, and a row built between the two has to find its statistics marked old already.
            _ = statistics;
            m_homeScreenManager = homeScreenManager;
            m_userManager = userManager;
            m_userDataManager = userDataManager;
            m_libraryManager = libraryManager;
            m_time = time;
            m_logger = logger;
            m_library = new LibraryChanges(time, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10));
        }

        /// <summary>What an answer was built from. An answer whose inputs differ from now's isn't the reader's any more.</summary>
        /// <param name="Access">The viewer's access (<see cref="ViewerAccess"/>).</param>
        /// <param name="Settings">The plugin's settings: Jellyfin replaces the object on a save, so this compares identities.</param>
        /// <param name="Catalogue">A theme shelf's day and catalogue files; empty for other rows.</param>
        /// <param name="Watched">The viewer's last change to what they've watched, for the rows that follow it at once.</param>
        private sealed record Inputs(string Access, PluginConfiguration? Settings, string Catalogue, long Watched);

        /// <summary>The settled changes an answer has seen; behind these it is out of date, but still the reader's.</summary>
        [StructLayout(LayoutKind.Auto)]
        private readonly record struct Epochs(long Viewer, long Library);

        // Epochs only go up from 0: an answer with these is always behind.
        private static readonly Epochs s_behind = new Epochs(-1, -1);

        private readonly record struct Flight(RowKey Key, Inputs Inputs);

        private sealed record Entry(RowRequest Request, QueryResult<BaseItemDto> Result, Inputs Inputs, Epochs Epochs, long BuiltAt, long Order)
        {
            public long LastRead { get; set; } // guarded by m_gate
        }

        // All guarded by m_gate.
        private sealed class Viewer
        {
            public Dictionary<RowKey, Entry> Rows { get; } = new Dictionary<RowKey, Entry>();

            /// <summary>Goes up with each change to what they've watched.</summary>
            public long Watched { get; set; }

            /// <summary>When that last happened, until it has settled.</summary>
            public long? WatchedAt { get; set; }

            /// <summary>Goes up when a run of those changes has settled.</summary>
            public long Epoch { get; set; }
        }

        /// <summary>
        /// The row's answer, for the page being built (<see cref="PageContext"/>): the kept one if it is still this
        /// viewer's, otherwise built now, once for everyone asking at the same time. <paramref name="payload"/> names a
        /// viewer the caller has authenticated. A row nobody registered is empty, and not kept.
        /// </summary>
        public QueryResult<BaseItemDto> Get(string section, HomeScreenSectionPayload payload, IQueryCollection? query)
        {
            if (m_homeScreenManager.GetSection(section) == null || m_userManager.GetUserById(payload.UserId) is not { } user)
            {
                return new QueryResult<BaseItemDto>(Array.Empty<BaseItemDto>());
            }

            RowRequest request = new RowRequest(section, payload, query);
            string access = ViewerAccess.Of(user);
            string catalogue = CatalogueOf(section);
            PluginConfiguration? settings = HomeScreenSectionsPlugin.Instance?.Configuration;
            Flight flight;
            Lazy<QueryResult<BaseItemDto>>? building;
            lock (m_gate)
            {
                Viewer viewer = ViewerOf(payload.UserId);
                Inputs inputs = InputsOf(viewer, section, access, settings, catalogue);
                Epochs epochs = EpochsOf(viewer, section);
                if (viewer.Rows.TryGetValue(request.Key, out Entry? entry) && entry.Inputs == inputs)
                {
                    TimeSpan age = m_time.GetElapsedTime(entry.BuiltAt);
                    bool behind = entry.Epochs != epochs;
                    if (age < (behind ? s_inUse : s_keptFor))
                    {
                        entry.LastRead = m_time.GetTimestamp();
                        if (behind || age >= MaxAge(section))
                        {
                            Enqueue(request.Key);
                        }

                        return entry.Result;
                    }
                }

                // The inputs are part of what is being joined: someone who asks after a change doesn't get the answer of
                // a build that began before it.
                flight = new Flight(request.Key, inputs);
                if (!m_building.TryGetValue(flight, out building))
                {
                    long order = ++m_order;
                    building = new Lazy<QueryResult<BaseItemDto>>(() => Build(request, inputs, epochs, order, rebuild: false));
                    m_building[flight] = building;
                }
            }

            try
            {
                return building.Value;
            }
            finally
            {
                lock (m_gate)
                {
                    if (m_building.TryGetValue(flight, out Lazy<QueryResult<BaseItemDto>>? current) && ReferenceEquals(current, building))
                    {
                        m_building.Remove(flight);
                    }
                }
            }
        }

        public override Task StartAsync(CancellationToken cancellationToken)
        {
            m_userDataManager.UserDataSaved += OnUserDataSaved;
            m_libraryManager.ItemAdded += OnItemChanged;
            m_libraryManager.ItemRemoved += OnItemChanged;
            m_libraryManager.ItemUpdated += OnItemChanged;
            lock (m_gate)
            {
                m_listening = true;
            }

            return base.StartAsync(cancellationToken);
        }

        public override Task StopAsync(CancellationToken cancellationToken)
        {
            StopListening();
            return base.StopAsync(cancellationToken);
        }

        public override void Dispose()
        {
            StopListening();
            base.Dispose();
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(WatchAsync(stoppingToken), RebuildAsync(stoppingToken));

        /// <summary>One look at what has settled since the last: queues the rows in use that are now out of date.</summary>
        internal void Settle()
        {
            bool library = m_library.TakeSettled();
            int queued = 0, viewers = 0;
            lock (m_gate)
            {
                if (library)
                {
                    m_libraryEpoch++;
                }

                foreach (Viewer viewer in m_viewers.Values)
                {
                    bool watched = viewer.WatchedAt is { } at && m_time.GetElapsedTime(at) >= s_viewerQuiet;
                    if (watched)
                    {
                        viewer.WatchedAt = null;
                        viewer.Epoch++;
                        viewers++;
                    }

                    foreach (KeyValuePair<RowKey, Entry> row in viewer.Rows)
                    {
                        if (m_time.GetElapsedTime(row.Value.BuiltAt) >= s_keptFor)
                        {
                            viewer.Rows.Remove(row.Key);
                        }
                        else if ((watched || library) && row.Value.Epochs != EpochsOf(viewer, row.Key.Section) && m_time.GetElapsedTime(row.Value.LastRead) < s_inUse)
                        {
                            Enqueue(row.Key);
                            queued++;
                        }
                    }
                }
            }

            if (queued > 0)
            {
                m_logger.LogInformation("Home Screen Sections: rebuilding {Rows} rows (library changed: {Library}; viewers who watched something: {Viewers})", queued, library, viewers);
            }
        }

        /// <summary>Rebuilds one queued row; false when none is waiting. The old answer stays if it fails.</summary>
        internal bool RebuildNext()
        {
            if (!m_queue.Reader.TryRead(out RowKey? key))
            {
                return false;
            }

            Entry? entry;
            lock (m_gate)
            {
                m_queued.Remove(key);
                entry = m_viewers.GetValueOrDefault(key.UserId)?.Rows.GetValueOrDefault(key);
            }

            if (entry == null)
            {
                return true;
            }

            try
            {
                if (m_userManager.GetUserById(key.UserId) is not { } user)
                {
                    Forget(key.UserId);
                    return true;
                }

                string access = ViewerAccess.Of(user);
                string catalogue = CatalogueOf(key.Section);
                PluginConfiguration? settings = HomeScreenSectionsPlugin.Instance?.Configuration;
                Inputs inputs;
                Epochs epochs;
                long order;
                lock (m_gate)
                {
                    Viewer viewer = ViewerOf(key.UserId);
                    inputs = InputsOf(viewer, key.Section, access, settings, catalogue);
                    epochs = EpochsOf(viewer, key.Section);
                    order = ++m_order;
                }

                using (PageContext.Enter(entry.Request.Page))
                {
                    Build(entry.Request, inputs, epochs, order, rebuild: true);
                }
            }
#pragma warning disable CA1031 // one row of many: the old answer stays, the rest are still rebuilt, and the next read queues it again
            catch (Exception e)
#pragma warning restore CA1031
            {
                m_logger.LogWarning(e, "Home Screen Sections: rebuilding {Section} failed", key.Section);
            }

            return true;
        }

        /// <summary>How many answers are kept for a viewer.</summary>
        internal int RowsOf(Guid userId)
        {
            lock (m_gate)
            {
                return m_viewers.GetValueOrDefault(userId)?.Rows.Count ?? 0;
            }
        }

        private static TimeSpan MaxAge(string section) => s_catalogueRows.Contains(section) ? s_catalogueMaxAge : s_maxAge;

        // Builds the row and keeps it with the inputs and epochs read before it began.
        private QueryResult<BaseItemDto> Build(RowRequest request, Inputs inputs, Epochs epochs, long order, bool rebuild)
        {
            long began = m_time.GetTimestamp();
            using RowBuild building = RowBuild.Begin(inputs.Access, needsCurrent: rebuild);
            QueryResult<BaseItemDto> result = m_homeScreenManager.InvokeResultsDelegate(request.Section, request.Payload, request.Query);
            if (rebuild && building.Outdated)
            {
                return result; // its statistics couldn't be computed (the statistics cache logged it): the old answer stays
            }

            // Built from old statistics: behind already, and rebuilt from current ones at once.
            Entry entry = new Entry(request, result, inputs, building.Outdated ? s_behind : epochs, began, order);
            lock (m_gate)
            {
                Viewer viewer = ViewerOf(request.Key.UserId);
                Entry? kept = viewer.Rows.GetValueOrDefault(request.Key);
                if (!m_listening // nothing would tell us it went out of date
                    || (rebuild && kept == null) // dropped meanwhile
                    || kept?.Order > order) // a later build finished first
                {
                    return result;
                }

                entry.LastRead = rebuild && kept != null ? kept.LastRead : began; // a rebuild isn't a read
                viewer.Rows[request.Key] = entry;
                if (building.Outdated)
                {
                    Enqueue(request.Key);
                }

                if (viewer.Rows.Count > c_rowsPerViewer)
                {
                    viewer.Rows.Remove(viewer.Rows.MinBy(r => r.Value.LastRead).Key);
                }
            }

            return result;
        }

        private void Forget(Guid userId)
        {
            lock (m_gate)
            {
                m_viewers.Remove(userId);
            }
        }

        // Called with m_gate held.
        private Viewer ViewerOf(Guid userId)
        {
            if (!m_viewers.TryGetValue(userId, out Viewer? viewer))
            {
                m_viewers[userId] = viewer = new Viewer();
            }

            return viewer;
        }

        // Called with m_gate held.
        private static Inputs InputsOf(Viewer viewer, string section, string access, PluginConfiguration? settings, string catalogue)
            => new Inputs(access, settings, catalogue, s_watchingRows.Contains(section) ? viewer.Watched : 0);

        // Called with m_gate held.
        private Epochs EpochsOf(Viewer viewer, string section) => new Epochs(viewer.Epoch, s_catalogueRows.Contains(section) ? 0 : m_libraryEpoch);

        // Called with m_gate held; an unbounded channel takes the key without waiting.
        private void Enqueue(RowKey key)
        {
            if (m_queued.Add(key))
            {
                m_queue.Writer.TryWrite(key);
            }
        }

        private void StopListening()
        {
            lock (m_gate)
            {
                m_listening = false;
            }

            m_userDataManager.UserDataSaved -= OnUserDataSaved;
            m_libraryManager.ItemAdded -= OnItemChanged;
            m_libraryManager.ItemRemoved -= OnItemChanged;
            m_libraryManager.ItemUpdated -= OnItemChanged;
        }

        // Runs inside Jellyfin's save (Emby.Server.Implementations/Library/UserDataManager.cs), after its commit.
        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            if (!s_userReasons.Contains(e.SaveReason))
            {
                return;
            }

            long now = m_time.GetTimestamp();
            lock (m_gate)
            {
                if (m_viewers.TryGetValue(e.UserId, out Viewer? viewer))
                {
                    viewer.Watched++;
                    viewer.WatchedAt = now;
                }
            }
        }

        private void OnItemChanged(object? sender, ItemChangeEventArgs e) => m_library.Changed();

        private async Task WatchAsync(CancellationToken stop)
        {
            using PeriodicTimer timer = new PeriodicTimer(s_tick, m_time);
            try
            {
                while (await timer.WaitForNextTickAsync(stop))
                {
                    try
                    {
                        Settle();
                    }
#pragma warning disable CA1031 // the loop's outermost frame: an exception leaving ExecuteAsync stops Jellyfin
                    catch (Exception e)
#pragma warning restore CA1031
                    {
                        m_logger.LogWarning(e, "Home Screen Sections: checking the row cache failed");
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // shutting down
            }
        }

        private async Task RebuildAsync(CancellationToken stop)
        {
            try
            {
                while (await m_queue.Reader.WaitToReadAsync(stop))
                {
                    long began = m_time.GetTimestamp();
                    int rows = 0;
                    while (!stop.IsCancellationRequested && RebuildNext())
                    {
                        rows++;
                    }

                    m_logger.LogInformation("Home Screen Sections: rebuilt {Rows} rows in {Seconds:0.0} s", rows, m_time.GetElapsedTime(began).TotalSeconds);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // shutting down
            }
        }

        // What a theme shelf is built from besides the library: the day (the weekly draw, the seasonal windows) and the
        // catalogue files.
        private string CatalogueOf(string section)
        {
            if (!s_catalogueRows.Contains(section))
            {
                return string.Empty;
            }

            string day = m_time.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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
    }
}
