using System.Globalization;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Helpers;
using Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections.RecentlyAdded;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections
{
    public sealed class NewShowsSection : IHomeScreenSection
    {
        private const int c_itemLimit = 16;
        private const int c_defaultWindowDays = 45;

        private sealed record SeasonPremiere(string ShowKey, Guid SeriesId, int SeasonNumber, DateTime Date);

        public string? Section => "NewShows";

        public string? DisplayText { get; set; } = "New Shows";

        public int? Limit => 1;

        public string? Route => null;

        public string? AdditionalData { get; set; }

        public object? OriginalPayload => null;

        private readonly RecentlyAddedShowsSection? m_showsSection;
        private readonly IUserManager m_userManager;
        private readonly ILibraryManager m_libraryManager;
        private readonly IDtoService m_dtoService;
        private readonly TimeProvider m_time;

        public NewShowsSection(
            IHomeScreenManager homeScreenManager,
            IUserManager userManager,
            ILibraryManager libraryManager,
            IDtoService dtoService,
            TimeProvider time)
        {
            m_time = time;
            m_showsSection = homeScreenManager.GetSection("RecentlyAddedShows") as RecentlyAddedShowsSection;
            m_userManager = userManager;
            m_libraryManager = libraryManager;
            m_dtoService = dtoService;
        }

        public IEnumerable<PluginConfigurationOption> GetPluginConfigurationOptions()
        {
            yield return PluginConfigurationHelper.CreateNumberBox("windowDays", "Window (days)",
                "A show appears while its latest season premiered within this many days.",
                "AdminNewShowsWindowDays", c_defaultWindowDays, false, null, 1, null, 1);
            yield return PluginConfigurationHelper.CreateTextBox("excludedLibraries", "Excluded Libraries",
                "Shows from these libraries never appear in the row. Library names, separated by commas.",
                "AdminNewShowsExcludedLibraries");
        }

        public QueryResult<BaseItemDto> GetResults(HomeScreenSectionPayload payload, IQueryCollection queryCollection)
        {
            User? user = m_userManager.GetUserById(payload.UserId);

            DtoOptions dtoOptions = new DtoOptions
            {
                Fields = new List<ItemFields>
                {
                    ItemFields.PrimaryImageAspectRatio,
                    ItemFields.Path,
                    ItemFields.DateCreated
                },
                ImageTypeLimit = 1,
                ImageTypes = new List<ImageType>
                {
                    ImageType.Primary,
                    ImageType.Thumb,
                    ImageType.Backdrop,
                }
            };

            HashSet<string> excludedLibraries = HomeScreenSectionPayload.GetEffectiveStringConfig(Section ?? string.Empty, "excludedLibraries").ToNameSet();
            DateTime now = m_time.GetUtcNow().UtcDateTime;
            DateTime oldest = now.AddDays(-GetWindowDays());

            Dictionary<(string ShowKey, int SeasonNumber), SeasonPremiere> seasons = new Dictionary<(string, int), SeasonPremiere>();
            Dictionary<(string ShowKey, int SeasonNumber), SeasonPremiere> firstEpisodes = new Dictionary<(string, int), SeasonPremiere>();

            foreach (VirtualFolderInfo virtualFolder in m_showsSection?.GetFolders(user) ?? Array.Empty<VirtualFolderInfo>())
            {
                if (excludedLibraries.Contains(virtualFolder.Name)
                    || m_libraryManager.GetParentItem(Guid.Parse(virtualFolder.ItemId), user?.Id) is not Folder folder)
                {
                    continue;
                }

                foreach (Season season in GetPremieredItems(user, folder, BaseItemKind.Season, oldest, now).OfType<Season>())
                {
                    if (season.IndexNumber > 0 && season.PremiereDate.HasValue)
                    {
                        KeepEarliest(seasons, new SeasonPremiere(GetShowKey(season.SeriesPresentationUniqueKey, season.SeriesId),
                            season.SeriesId, season.IndexNumber.Value, season.PremiereDate.Value));
                    }
                }

                foreach (Episode episode in GetPremieredItems(user, folder, BaseItemKind.Episode, oldest, now).OfType<Episode>())
                {
                    if (episode.ParentIndexNumber > 0 && episode.IndexNumber <= 1 && episode.PremiereDate.HasValue)
                    {
                        KeepEarliest(firstEpisodes, new SeasonPremiere(GetShowKey(episode.SeriesPresentationUniqueKey, episode.SeriesId),
                            episode.SeriesId, episode.ParentIndexNumber.Value, episode.PremiereDate.Value));
                    }
                }
            }

            List<SeasonPremiere> premieres = firstEpisodes.Values.ToList();

            foreach (SeasonPremiere season in seasons.Values)
            {
                if (firstEpisodes.ContainsKey((season.ShowKey, season.SeasonNumber)))
                {
                    continue;
                }

                DateTime? firstEpisodeDate = GetFirstEpisodeDate(user, season);

                if (firstEpisodeDate == null)
                {
                    premieres.Add(season);
                }
                else if (firstEpisodeDate >= oldest && firstEpisodeDate <= now)
                {
                    premieres.Add(season with { Date = firstEpisodeDate.Value });
                }
            }

            BaseItem[] shows = premieres
                .GroupBy(x => x.ShowKey, StringComparer.Ordinal)
                .Select(x => x.OrderByDescending(y => y.SeasonNumber).First())
                .OrderByDescending(x => x.Date)
                .Select(x => m_libraryManager.GetItemById<Series>(x.SeriesId, user)) // as the viewer: a series can be rated above its episodes
                .OfType<Series>()
                .Take(c_itemLimit)
                .ToArray();

            return new QueryResult<BaseItemDto>(Array.ConvertAll(shows,
                i => m_dtoService.GetBaseItemDto(i, dtoOptions, user)));
        }

        private static IReadOnlyList<BaseItem> GetPremieredItems(User? user, Folder folder, BaseItemKind itemKind, DateTime oldest, DateTime newest)
        {
            return folder.GetItems(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { itemKind },
                MinPremiereDate = oldest,
                MaxPremiereDate = newest,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
                IsMissing = false,
                IsVirtualItem = false,
                Recursive = true,
                ParentId = folder.Id,
                EnableTotalRecordCount = false,
                GroupByPresentationUniqueKey = false
            }).Items;
        }

        private DateTime? GetFirstEpisodeDate(User? user, SeasonPremiere season)
        {
            return m_libraryManager.GetItemList(new InternalItemsQuery(user)
                {
                    SeriesPresentationUniqueKey = season.ShowKey,
                    ParentIndexNumber = season.SeasonNumber,
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
                    IsMissing = false,
                    IsVirtualItem = false,
                    EnableTotalRecordCount = false,
                    GroupByPresentationUniqueKey = false
                })
                .Where(x => x.IndexNumber <= 1 && x.PremiereDate.HasValue)
                .Min(x => x.PremiereDate);
        }

        private static void KeepEarliest(Dictionary<(string ShowKey, int SeasonNumber), SeasonPremiere> premieres, SeasonPremiere premiere)
        {
            if (premiere.SeriesId == Guid.Empty)
            {
                return; // nothing to show it as, and Jellyfin throws when asked for an empty id
            }

            (string, int) key = (premiere.ShowKey, premiere.SeasonNumber);

            if (!premieres.TryGetValue(key, out SeasonPremiere? known) || premiere.Date < known.Date)
            {
                premieres[key] = premiere;
            }
        }

        private static string GetShowKey(string? seriesPresentationUniqueKey, Guid seriesId)
        {
            return string.IsNullOrEmpty(seriesPresentationUniqueKey)
                ? seriesId.ToString("N", CultureInfo.InvariantCulture)
                : seriesPresentationUniqueKey;
        }

        private int GetWindowDays()
        {
            string? value = PageContext.Settings(HomeScreenSectionsPlugin.Instance?.Configuration)
                .FirstOrDefault(x => x.SectionId == Section)?.PluginConfigurations
                .FirstOrDefault(x => x.Key == "windowDays")?.Value;

            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double days) && days >= 1
                ? (int)days
                : c_defaultWindowDays;
        }

        public IEnumerable<IHomeScreenSection> CreateInstances(Guid? userId, int instanceCount)
        {
            yield return this;
        }

        public HomeScreenSectionInfo GetInfo()
        {
            return new HomeScreenSectionInfo
            {
                Section = Section,
                DisplayText = DisplayText,
                AdditionalData = AdditionalData,
                Route = Route,
                Limit = Limit ?? 1,
                OriginalPayload = OriginalPayload,
                ViewMode = SectionViewMode.Portrait,
                PluginConfigurationOptions = GetPluginConfigurationOptions().ToArray()
            };
        }
    }
}
