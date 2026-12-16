using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Helpers;
using Jellyfin.Plugin.HomeScreenSections.JellyfinVersionSpecific;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections.RecentlyAdded
{
    public class RecentlyAddedShowsSection : RecentlyAddedSectionBase
    {
        private const int c_showLimit = 16;
        private const int c_episodeLimit = 100;
        private const int c_lookbackDays = 7;
        private const int c_lookbackGrowth = 4;
        private const int c_lookbackSteps = 4;
        private const int c_directLookupLimit = 32;

        private readonly ILogger<RecentlyAddedShowsSection> m_logger;
        
        public override string? Section => "RecentlyAddedShows";

        public override string? DisplayText { get; set; } = "Recently Added Shows";

        public override string? Route => "tvshows";

        public override string? AdditionalData { get; set; } = "tvshows";

        protected override BaseItemKind SectionItemKind => BaseItemKind.Series;

        protected override CollectionType CollectionType => CollectionType.tvshows;
        
        protected override CollectionTypeOptions CollectionTypeOptions => CollectionTypeOptions.tvshows;

        protected override string? LibraryId => HomeScreenSectionsPlugin.Instance?.Configuration?.DefaultTVShowsLibraryId;

        protected override SectionViewMode DefaultViewMode => SectionViewMode.Landscape;

        public RecentlyAddedShowsSection(IUserViewManager userViewManager,
            IUserManager userManager,
            ILibraryManager libraryManager,
            IDtoService dtoService,
            IServiceProvider serviceProvider,
            ILogger<RecentlyAddedShowsSection> logger) : base(userViewManager, userManager, libraryManager, dtoService, serviceProvider)
        {
            m_logger = logger;
        }

        protected override IEnumerable<PluginConfigurationOption> GetPluginConfigurationOptionsInternal()
        {
            yield return PluginConfigurationHelper.CreateDropdown("itemType", "Item Type",
                "What type of item do you want to display?", new Dictionary<string, string>()
                {
                    { "shows", "Shows" },
                    { "episodes", "Episodes" }
                }, "AdminRecentlyAddedShowsItemTypeDropdown", "shows", true);
        }

        protected override IEnumerable<BaseItem> GetItems(User? user, DtoOptions dtoOptions, VirtualFolderInfo[] folders, bool? isPlayed, HomeScreenSectionPayload payload, Folder? folderOverride = null)
        {
            string itemType = HomeScreenSectionPayload.GetEffectiveStringConfig(Section ?? string.Empty, "itemType", "shows");

            if (itemType == "shows")
            {
                return GetShowItems(user, dtoOptions, folders, isPlayed);
            }

            if (itemType == "episodes")
            {
                return GetEpisodeItems(user, dtoOptions, folders, isPlayed);
            }
            
            return Enumerable.Empty<BaseItem>();
        }

        internal override IEnumerable<(BaseItem Item, DateTime SortDate)> GetDatedItems(User? user, DtoOptions dtoOptions, VirtualFolderInfo[] folders, bool? isPlayed, HomeScreenSectionPayload payload)
        {
            return GetDatedShowItems(user, dtoOptions, folders, isPlayed);
        }

        private IEnumerable<BaseItem> GetShowItems(User? user, DtoOptions dtoOptions, VirtualFolderInfo[] folders,
            bool? isPlayed)
        {
            return GetDatedShowItems(user, dtoOptions, folders, isPlayed).Select(x => x.Item);
        }

        private IEnumerable<(BaseItem Item, DateTime SortDate)> GetDatedShowItems(User? user, DtoOptions dtoOptions, VirtualFolderInfo[] folders,
            bool? isPlayed)
        {
            IEnumerable<BaseItem> candidateShows = folders.SelectMany(x =>
            {
                var item = m_libraryManager.GetParentItem(Guid.Parse(x.ItemId), user?.Id);

                if (item is not Folder folder)
                {
                    folder = m_libraryManager.GetUserRootFolder();
                }

                return folder.GetItems(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = new[]
                    {
                        SectionItemKind
                    },
                    DtoOptions = dtoOptions,
                    EnableTotalRecordCount = false
                }).Items;
            })
            .DistinctBy(x => x.Id);

            // Filter watch status in memory to avoid expensive database query
            if (isPlayed.HasValue && user != null)
            {
                candidateShows = candidateShows.Where(x => x.IsPlayedVersionSpecific(user) == isPlayed.Value);
            }

            BaseItem[] shows = candidateShows.ToArray();
            Guid[] topParentIds = m_libraryManager.RootFolder.Children.Select(x => x.Id).ToArray();

            if (topParentIds.Length == 0 || shows.Length <= c_directLookupLimit)
            {
                return shows
                    .Select(x => (Item: x, SortDate: GetSortDateForItem(x, user, dtoOptions)))
                    .OrderByDescending(x => x.SortDate)
                    .Take(c_showLimit);
            }

            Dictionary<Guid, DateTime> sortDates = new Dictionary<Guid, DateTime>();
            DateTime now = DateTime.UtcNow;

            for (int step = 0; ; step++)
            {
                bool lastStep = step == c_lookbackSteps - 1;
                DateTime oldestRequested = now.AddDays(-c_lookbackDays * Math.Pow(c_lookbackGrowth, step));
                int episodeLimit = c_episodeLimit * (int)Math.Pow(c_lookbackGrowth, step);

                Dictionary<string, DateTime> newestEpisodes = new Dictionary<string, DateTime>(StringComparer.Ordinal);
                DateTime oldestSeen = oldestRequested;

                foreach (Guid topParentId in topParentIds)
                {
                    IReadOnlyList<BaseItem> episodes = m_libraryManager.GetItemList(new InternalItemsQuery(user)
                    {
                        TopParentIds = new[] { topParentId },
                        IncludeItemTypes = new[] { BaseItemKind.Episode },
                        OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
                        DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
                        IsMissing = false,
                        IsVirtualItem = false,
                        EnableTotalRecordCount = false,
                        GroupByPresentationUniqueKey = false,
                        MinDateCreated = oldestRequested,
                        Limit = episodeLimit
                    });

                    foreach (Episode episode in episodes.OfType<Episode>())
                    {
                        string? seriesKey = episode.SeriesPresentationUniqueKey;

                        if (!string.IsNullOrEmpty(seriesKey)
                            && (!newestEpisodes.TryGetValue(seriesKey, out DateTime newest) || episode.DateCreated > newest))
                        {
                            newestEpisodes[seriesKey] = episode.DateCreated;
                        }
                    }

                    if (episodes.Count >= episodeLimit && episodes[^1].DateCreated > oldestSeen)
                    {
                        oldestSeen = episodes[^1].DateCreated;
                    }
                }

                (BaseItem Show, DateTime LatestPossible)[] byLatestPossible = shows
                    .Select(x => (Show: x, LatestPossible: GetLatestPossibleSortDate(x, newestEpisodes, oldestSeen)))
                    .OrderByDescending(x => x.LatestPossible)
                    .ToArray();

                bool lookFurtherBack = false;

                foreach ((BaseItem show, DateTime latestPossible) in byLatestPossible)
                {
                    if (sortDates.Count >= c_showLimit
                        && latestPossible < sortDates.Values.OrderByDescending(x => x).ElementAt(c_showLimit - 1))
                    {
                        break;
                    }

                    if (sortDates.ContainsKey(show.Id))
                    {
                        continue;
                    }

                    if (latestPossible <= oldestSeen && !lastStep && shows.Length - sortDates.Count > c_directLookupLimit)
                    {
                        lookFurtherBack = true;
                        break;
                    }

                    sortDates[show.Id] = GetSortDateForItem(show, user, dtoOptions);
                }

                if (!lookFurtherBack)
                {
                    break;
                }
            }

            return shows
                .Where(x => sortDates.ContainsKey(x.Id))
                .Select(x => (Item: x, SortDate: sortDates[x.Id]))
                .OrderByDescending(x => x.SortDate)
                .Take(c_showLimit);
        }

        private static DateTime GetLatestPossibleSortDate(BaseItem show, Dictionary<string, DateTime> newestEpisodes, DateTime oldestSeen)
        {
            string? seriesKey = (show as Series)?.GetPresentationUniqueKey();

            if (string.IsNullOrEmpty(seriesKey))
            {
                return DateTime.MaxValue;
            }

            DateTime latestPossible = show.DateCreated > oldestSeen ? show.DateCreated : oldestSeen;

            if (newestEpisodes.TryGetValue(seriesKey, out DateTime newestEpisode) && newestEpisode > latestPossible)
            {
                latestPossible = newestEpisode;
            }

            return latestPossible;
        }

        private IEnumerable<BaseItem> GetEpisodeItems(User? user, DtoOptions dtoOptions, VirtualFolderInfo[] folders,
            bool? isPlayed)
        {
            return folders.SelectMany(x =>
            {
                var item = m_libraryManager.GetParentItem(Guid.Parse(x.ItemId), user?.Id);

                if (item is not Folder folder)
                {
                    folder = m_libraryManager.GetUserRootFolder();
                }

                return folder.GetItems(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = new[]
                    {
                        BaseItemKind.Episode
                    },
                    DtoOptions = dtoOptions,
                    IsPlayed = isPlayed,
                    OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
                    Limit = 16,
                    IsMissing = false,
                    Recursive = true,
                    ParentId = folder.Id
                }).Items;
            }).DistinctBy(x => x.Id)
            .OrderByDescending(x => GetSortDateForItem(x, user, dtoOptions))
            .Take(16);
        }

        protected override DateTime GetSortDateForItem(BaseItem item, User? user, DtoOptions dtoOptions)
        {
            DateTime? dateCreated = null;
            
            if (item is Series series)
            {
                string? seriesKey = series.GetPresentationUniqueKey();

                InternalItemsQuery query = new InternalItemsQuery(user)
                {
                    AncestorWithPresentationUniqueKey = null,
                    SeriesPresentationUniqueKey = seriesKey,
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
                    DtoOptions = dtoOptions,
                    IsMissing = false,
                    IsVirtualItem = false,
                    EnableTotalRecordCount = false,
                    Limit = 1
                };

                BaseItem? latestItemAddedForShow = m_libraryManager.GetItemList(query).FirstOrDefault();

                dateCreated = latestItemAddedForShow?.DateCreated;
            }
            else if (item is Season season)
            {
                List<BaseItem>? seasonEpisodes = season.GetEpisodes(user, dtoOptions, false);
                dateCreated = (seasonEpisodes?.Any() ?? false) ? seasonEpisodes.Max(x => x.DateCreated) : null;
                
                m_logger.LogInformation($"Season '{season.Name}' has been sorted based on an episode having a date created of: {dateCreated}.");
            }

            if (dateCreated == null)
            {
                dateCreated = base.GetSortDateForItem(item, user, dtoOptions);
                m_logger.LogInformation($"Item '{item.Name}' has been sorted based on the default behaviour with a value of: {dateCreated}.");
            }
            
            return dateCreated.Value;
        }
    }
}
