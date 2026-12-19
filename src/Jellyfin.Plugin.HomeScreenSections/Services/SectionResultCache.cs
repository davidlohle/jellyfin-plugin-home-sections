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
    /// homelab: each row's answer, kept for a viewer and a page (the user, 2026-12-19: rows like New Episodes and
    /// Continue Watching took 300-600 ms on every visit, most of it building cards one item at a time). An answer is
    /// kept 10 minutes at most; a viewer's answers are dropped when their watch data changes (playing, marking
    /// watched), and everyone's when items are added to or removed from the library.
    /// </summary>
    public class SectionResultCache
    {
        private static readonly TimeSpan s_maxAge = TimeSpan.FromMinutes(10);

        private sealed record Entry(Guid UserId, DateTime At, QueryResult<BaseItemDto> Result);

        private readonly ConcurrentDictionary<string, Entry> m_entries = new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);
        private readonly ILogger<SectionResultCache> m_logger;

        public SectionResultCache(IUserDataManager userDataManager, ILibraryManager libraryManager, ILogger<SectionResultCache> logger)
        {
            m_logger = logger;
            userDataManager.UserDataSaved += (_, e) =>
            {
                if (e.SaveReason != UserDataSaveReason.UpdateUserRating)
                {
                    ClearUser(e.UserId);
                }
            };
            libraryManager.ItemAdded += (_, _) => m_entries.Clear();
            libraryManager.ItemRemoved += (_, _) => m_entries.Clear();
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

        public QueryResult<BaseItemDto> GetOrCompute(Guid userId, string key, Func<QueryResult<BaseItemDto>> compute)
        {
            DateTime now = DateTime.UtcNow;
            if (m_entries.TryGetValue(key, out Entry? entry) && now - entry.At < s_maxAge)
            {
                return entry.Result;
            }

            QueryResult<BaseItemDto> result = compute();
            m_entries[key] = new Entry(userId, now, result);

            // Now and then, drop what has aged out.
            if (m_entries.Count > 256)
            {
                foreach (KeyValuePair<string, Entry> old in m_entries.Where(x => now - x.Value.At >= s_maxAge))
                {
                    m_entries.TryRemove(old.Key, out _);
                }
            }

            return result;
        }

        public void ClearUser(Guid userId)
        {
            foreach (KeyValuePair<string, Entry> e in m_entries.Where(x => x.Value.UserId == userId))
            {
                m_entries.TryRemove(e.Key, out _);
            }
        }

        private static string Normalise(string value)
            => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime d)
                ? d.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : value;
    }
}
