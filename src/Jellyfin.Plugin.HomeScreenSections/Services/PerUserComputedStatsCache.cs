using Jellyfin.Plugin.HomeScreenSections.Library;
using System.Collections.Concurrent;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    // In-memory, per-user cache for expensive scoring/candidate-scanning work
    // that sections would otherwise redo on every home screen load.
    // Entries are marked stale per user via UserDataSaved rather than a timer,
    // and are refreshed in the background while the stale value is served.
    // maxAge below is only a fallback in case that event is missed.
    public class PerUserComputedStatsCache
    {
        private readonly ConcurrentDictionary<(Guid UserId, string Key), CacheEntry> m_entries = new();
        private readonly ConcurrentDictionary<(Guid UserId, string Key), byte> m_inProgress = new();
        private readonly ConcurrentDictionary<(Guid UserId, string Key), object> m_locks = new();
        private readonly ConcurrentDictionary<Guid, int> m_changes = new(); // homelab: how often each viewer's data changed
        private readonly ILogger<PerUserComputedStatsCache> m_logger;
        private readonly TimeProvider m_time; // homelab
        private readonly IUserManager m_userManager; // homelab

        public PerUserComputedStatsCache(IUserDataManager userDataManager, ILogger<PerUserComputedStatsCache> logger, TimeProvider time, IUserManager userManager)
        {
            m_time = time;
            m_userManager = userManager;
            m_logger = logger;
            userDataManager.UserDataSaved += OnUserDataSaved;
        }

        private class CacheEntry
        {
            public required object Data { get; init; }

            public DateTime ComputedAt { get; set; }

            public bool ClearOnUserDataChange { get; init; } = true;

            // homelab: the access of the viewer it was computed for (Library/ViewerAccess.cs).
            public required string Access { get; init; }
        }

        // Only these two save reasons actually change anything our scores
        // depend on (PlayCount/Played). PlaybackStart/PlaybackProgress fire
        // repeatedly during normal playback (position ticks for resume
        // support) and would thrash every active viewer's cache for no
        // reason; UpdateUserRating is the personal star rating, which none
        // of these sections read.
        private static readonly HashSet<UserDataSaveReason> RelevantSaveReasons = new()
        {
            UserDataSaveReason.PlaybackFinished,
            UserDataSaveReason.TogglePlayed
        };

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            if (!RelevantSaveReasons.Contains(e.SaveReason))
            {
                return;
            }

            // homelab: counted before the entries are marked, for a computation in flight (ComputeAndStore).
            m_changes.AddOrUpdate(e.UserId, 1, (_, n) => n + 1);

            foreach (KeyValuePair<(Guid UserId, string Key), CacheEntry> pair in m_entries.Where(x => x.Key.UserId == e.UserId && x.Value.ClearOnUserDataChange))
            {
                pair.Value.ComputedAt = DateTime.MinValue;
            }
        }

        // Computes inline the first time a key is needed; afterwards a stale value is
        // returned straight away and refreshed in the background.
        // Returns false only if the computation throws.
        public bool TryGetOrCompute<T>(Guid userId, string key, TimeSpan maxAge, Func<T> compute, out T value, Func<T, bool>? isCacheable = null, bool clearOnUserDataChange = true)
            where T : notnull
        {
            // homelab: a library's page computes over that library alone, so its results are kept apart from home's.
            (Guid UserId, string Key) cacheKey = (userId, PageContext.Library is { } library ? library + "/" + key : key);

            // homelab: a row being kept decides what is fresh enough for it, and refreshes it itself (Services/RowBuild.cs).
            RowBuild? row = RowBuild.Current;
            string access = row?.Access ?? AccessContext.Access ?? AccessOf(userId);
            if (m_entries.TryGetValue(cacheKey, out CacheEntry? entry) && entry.Data is T typed && IsUsable(entry, maxAge, row, access))
            {
                if (row != null)
                {
                    value = typed;
                    return true;
                }

                if (m_time.GetUtcNow().UtcDateTime - entry.ComputedAt >= maxAge && m_inProgress.TryAdd(cacheKey, 0))
                {
                    Task.Run(() =>
                    {
                        try
                        {
                            ComputeAndStore(cacheKey, compute, isCacheable, clearOnUserDataChange, access);
                        }
                        catch (Exception ex)
                        {
                            m_logger.LogError(ex, "Error refreshing cached stats for user {UserId}, key {Key}", userId, key);
                        }
                        finally
                        {
                            m_inProgress.TryRemove(cacheKey, out _);
                        }
                    });
                }

                value = typed;
                return true;
            }

            lock (m_locks.GetOrAdd(cacheKey, _ => new object()))
            {
                if (m_entries.TryGetValue(cacheKey, out CacheEntry? computedEntry) && computedEntry.Data is T computedTyped && IsUsable(computedEntry, maxAge, row, access))
                {
                    value = computedTyped;
                    return true;
                }

                try
                {
                    value = ComputeAndStore(cacheKey, compute, isCacheable, clearOnUserDataChange, access);
                    return true;
                }
                catch (Exception ex)
                {
                    m_logger.LogError(ex, "Error computing cached stats for user {UserId}, key {Key}", userId, key);
                    row?.MarkOutdated();
                }
            }

            value = default!;
            return false;
        }

        private string AccessOf(Guid userId)
            => userId != Guid.Empty && m_userManager.GetUserById(userId) is { } user ? ViewerAccess.Of(user) : string.Empty;

        // homelab: never what was computed for another access. Outside a row being kept (a page listing its rows), any other
        // there is, refreshed behind the reader, as upstream has it.
        private bool IsUsable(CacheEntry entry, TimeSpan maxAge, RowBuild? row, string access)
        {
            if (entry.Access != access)
            {
                return false;
            }

            if (row == null)
            {
                return true;
            }

            if (m_time.GetUtcNow().UtcDateTime - entry.ComputedAt >= maxAge)
            {
                if (row.NeedsCurrent)
                {
                    return false;
                }

                row.MarkOutdated();
            }

            return true;
        }

        private T ComputeAndStore<T>((Guid UserId, string Key) cacheKey, Func<T> compute, Func<T, bool>? isCacheable, bool clearOnUserDataChange, string access)
            where T : notnull
        {
            int changes = m_changes.GetValueOrDefault(cacheKey.UserId);
            T computed = compute();

            if (isCacheable == null || isCacheable(computed))
            {
                CacheEntry entry = new CacheEntry { Data = computed, ComputedAt = m_time.GetUtcNow().UtcDateTime, ClearOnUserDataChange = clearOnUserDataChange, Access = access };
                m_entries[cacheKey] = entry;

                // homelab: what the viewer watched while this was computed isn't in it. Checked after storing: a change
                // counted later finds the entry and marks it.
                if (clearOnUserDataChange && m_changes.GetValueOrDefault(cacheKey.UserId) != changes)
                {
                    entry.ComputedAt = DateTime.MinValue;
                }
            }

            return computed;
        }
    }
}
