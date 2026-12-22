using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections.RecentlyAdded
{
    // homelab: a show sorts by its newest episode's date, or its own when it has none (GetSortDateForItem). Asking for
    // that is a query per show, so the newest episodes of the row's libraries are read first, in steps that widen only
    // when needed, and only the shows that can still reach the row are dated. The same shows in the same order.
    public sealed partial class RecentlyAddedShowsSection
    {
        private const int c_showLimit = 16;

        // Up to this many shows, a query each is no more than the steps below would cost.
        private const int c_directLookupLimit = 32;

        // The newest episodes to read: 100 of the last 7 days, 400 of the last 28, 1,600 of the last 112, then 6,400 and
        // up of any age, until enough shows are found or there are no more episodes. The days are only there to let the
        // database stop early.
        private const int c_episodeLimit = 100;
        private const int c_lookbackDays = 7;
        private const int c_lookbackGrowth = 4;
        private const int c_datedSteps = 3;

        internal override IEnumerable<(BaseItem Item, DateTime SortDate)> GetDatedItems(User? user, DtoOptions dtoOptions, VirtualFolderInfo[] folders, bool? isPlayed, HomeScreenSectionPayload payload)
        {
            return GetShowItems(user, dtoOptions, folders, isPlayed);
        }

        private (BaseItem Item, DateTime SortDate)[] TakeNewest(BaseItem[] shows, VirtualFolderInfo[] folders, User? user, DtoOptions dtoOptions)
        {
            if (shows.Length <= c_directLookupLimit)
            {
                return Newest(shows, shows.ToDictionary(x => x.Id, x => GetSortDateForItem(x, user, dtoOptions)));
            }

            // The libraries the shows came from, which the viewer may open.
            List<BaseItem> libraries = folders.Select(x => m_libraryManager.GetParentItem(Guid.Parse(x.ItemId), user?.Id)).ToList();
            Dictionary<Guid, DateTime> dates = new Dictionary<Guid, DateTime>();
            NewestEpisodes episodes;
            int step = 0;
            do
            {
                episodes = ReadNewestEpisodes(libraries, user, step++);
            }
            while (!DateContenders(shows, episodes, dates, user, dtoOptions));

            return Newest(shows, dates);
        }

        // Dates the shows that can be in the row, latest possible first. False when that needs older episodes: a show
        // whose newest episode is older than those read could still be next.
        private bool DateContenders(BaseItem[] shows, NewestEpisodes episodes, Dictionary<Guid, DateTime> dates, User? user, DtoOptions dtoOptions)
        {
            PriorityQueue<Guid, DateTime> row = new PriorityQueue<Guid, DateTime>(); // the best 16 so far, the oldest at its head
            foreach ((BaseItem show, DateTime latestPossible, bool isKnown) in shows
                .Select(show => (Show: show, Bound: episodes.LatestPossible(show)))
                .Select(x => (x.Show, x.Bound.Date, x.Bound.IsKnown))
                .OrderByDescending(x => x.Date))
            {
                if (row.Count == c_showLimit && row.TryPeek(out _, out DateTime last) && latestPossible < last)
                {
                    break;
                }

                if (!dates.TryGetValue(show.Id, out DateTime date))
                {
                    if (!isKnown)
                    {
                        return false;
                    }

                    dates[show.Id] = date = GetSortDateForItem(show, user, dtoOptions);
                }

                row.Enqueue(show.Id, date);
                if (row.Count > c_showLimit)
                {
                    row.Dequeue();
                }
            }

            return true;
        }

        private NewestEpisodes ReadNewestEpisodes(List<BaseItem> libraries, User? user, int step)
        {
            int growth = (int)Math.Pow(c_lookbackGrowth, step);
            int limit = c_episodeLimit * growth;
            DateTime? oldest = step < c_datedSteps ? m_serviceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime.AddDays(-c_lookbackDays * growth) : null;
            IReadOnlyList<BaseItem> read = m_libraryManager.GetItemList(
                new InternalItemsQuery(user)
                {
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
                    DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
                    IsMissing = false,
                    IsVirtualItem = false,
                    EnableTotalRecordCount = false,
                    GroupByPresentationUniqueKey = false,
                    MinDateCreated = oldest,
                    Limit = limit
                },
                libraries);
            return new NewestEpisodes(read, read.Count >= limit ? read[^1].DateCreated : oldest);
        }

        private static (BaseItem Item, DateTime SortDate)[] Newest(BaseItem[] shows, Dictionary<Guid, DateTime> dates)
            => shows.Where(x => dates.ContainsKey(x.Id))
                .Select(x => (Item: x, SortDate: dates[x.Id]))
                .OrderByDescending(x => x.SortDate)
                .Take(c_showLimit)
                .ToArray();

        /// <summary>The newest episode date of each show that has one among the episodes read.</summary>
        private sealed class NewestEpisodes
        {
            private readonly Dictionary<string, DateTime> m_byShow = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            private readonly DateTime? m_readBackTo;

            /// <param name="episodes">Newest first.</param>
            /// <param name="readBackTo">Every episode newer than this was read; null when every episode was.</param>
            public NewestEpisodes(IReadOnlyList<BaseItem> episodes, DateTime? readBackTo)
            {
                m_readBackTo = readBackTo;
                foreach (Episode episode in episodes.OfType<Episode>())
                {
                    if (!string.IsNullOrEmpty(episode.SeriesPresentationUniqueKey))
                    {
                        m_byShow.TryAdd(episode.SeriesPresentationUniqueKey, episode.DateCreated);
                    }
                }
            }

            /// <summary>
            /// The latest date a show can sort by. Not known when its newest episode is older than those read: then it
            /// is no later than they go back.
            /// </summary>
            public (DateTime Date, bool IsKnown) LatestPossible(BaseItem show)
            {
                string? key = (show as Series)?.GetPresentationUniqueKey();
                if (string.IsNullOrEmpty(key))
                {
                    return (DateTime.MaxValue, true);
                }

                if (m_byShow.TryGetValue(key, out DateTime newest))
                {
                    return (newest, true);
                }

                if (m_readBackTo is not { } readBackTo)
                {
                    return (show.DateCreated, true);
                }

                // It has older episodes, or none and its own date: ask when that date is newer, look further back when not.
                return show.DateCreated > readBackTo ? (show.DateCreated, true) : (readBackTo, false);
            }
        }
    }
}
