using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Helpers;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections.RecentlyAdded
{
    public class RecentlyAddedMixedSection : IHomeScreenSection
    {
        private const int c_itemLimit = 16;

        public string? Section => "RecentlyAddedMixed";

        public string? DisplayText { get; set; } = "Recently Added";

        public int? Limit => 1;

        public string? Route => null;

        public string? AdditionalData { get; set; } = null;

        public object? OriginalPayload => null;

        private readonly RecentlyAddedSectionBase?[] m_sections;
        private readonly IUserManager m_userManager;
        private readonly IDtoService m_dtoService;

        public RecentlyAddedMixedSection(
            IHomeScreenManager homeScreenManager,
            IUserManager userManager,
            IDtoService dtoService)
        {
            m_sections = new[]
            {
                homeScreenManager.GetSection("RecentlyAddedMovies") as RecentlyAddedSectionBase,
                homeScreenManager.GetSection("RecentlyAddedShows") as RecentlyAddedSectionBase
            };
            m_userManager = userManager;
            m_dtoService = dtoService;
        }

        public IEnumerable<PluginConfigurationOption> GetPluginConfigurationOptions()
        {
            yield return PluginConfigurationHelper.CreateTextBox("excludedLibraries", "Excluded Libraries",
                "Items from these libraries never appear in the row. Library names, separated by commas.",
                "AdminRecentlyAddedMixedExcludedLibraries");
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

            PluginConfiguration? config = HomeScreenSectionsPlugin.Instance?.Configuration;
            SectionSettings? sectionSettings = PageContext.Settings(config).FirstOrDefault(x => x.SectionId == Section);
            bool? isPlayed = sectionSettings?.HideWatchedItems == true ? false : null;

            HashSet<string> excludedLibraries = HomeScreenSectionPayload.GetEffectiveStringConfig(Section ?? string.Empty, "excludedLibraries").ToNameSet();

            BaseItem[] items = m_sections
                .OfType<RecentlyAddedSectionBase>()
                .SelectMany(section =>
                {
                    VirtualFolderInfo[] folders = section.GetFolders(user)
                        .Where(x => !excludedLibraries.Contains(x.Name))
                        .ToArray();

                    return section.GetDatedItems(user, dtoOptions, folders, isPlayed, payload);
                })
                .DistinctBy(x => x.Item.Id)
                .OrderByDescending(x => x.SortDate)
                .Take(c_itemLimit)
                .Select(x => x.Item)
                .ToArray();

            return new QueryResult<BaseItemDto>(Array.ConvertAll(items,
                i => m_dtoService.GetBaseItemDto(i, dtoOptions, user)));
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
                AllowHideWatched = true,
                PluginConfigurationOptions = GetPluginConfigurationOptions().ToArray()
            };
        }
    }
}
