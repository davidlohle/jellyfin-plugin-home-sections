using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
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
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections
{
    /// <summary>
    /// homelab: curated theme rows. A library's page shows a few themes from that library's catalogue
    /// (&lt;ThemesDirectory&gt;/&lt;library&gt;.json, written and reviewed in Git): any pinned themes, the themes whose
    /// dates cover today (Christmas in December), then this week's draw from the rest. On home, the same row shows
    /// the pinned themes and the seasonal ones of the libraries named in "seasonalFrom", and no weekly draw. The draw is seeded by the ISO week
    /// and the library, so everyone sees the same shelves all week and they change each week. A theme's films are
    /// found by their TMDb id in the page's library, in the catalogue's order; films the library doesn't hold, or
    /// the viewer may not see, are left out.
    /// </summary>
    public class ThemeSection : IHomeScreenSection
    {
        private const int c_defaultSeasonal = 2;
        private const int c_minFilms = 6;

        private static readonly ConcurrentDictionary<string, (DateTime Written, Catalogue Catalogue)> s_catalogues = new();
        private static readonly ConcurrentDictionary<(Guid User, Guid Folder), (DateTime Built, Dictionary<string, Guid> ByTmdb)> s_libraryMaps = new();

        public string? Section => "Theme";

        public string? DisplayText { get; set; } = "Theme";

        public int? Limit => 8;

        public string? Route => null;

        public string? AdditionalData { get; set; }

        public object? OriginalPayload => null;

        private readonly IUserManager m_userManager;
        private readonly ILibraryManager m_libraryManager;
        private readonly IDtoService m_dtoService;
        private readonly ILogger<ThemeSection> m_logger;

        public ThemeSection(IUserManager userManager, ILibraryManager libraryManager, IDtoService dtoService, ILogger<ThemeSection> logger)
        {
            m_userManager = userManager;
            m_libraryManager = libraryManager;
            m_dtoService = dtoService;
            m_logger = logger;
        }

        public IEnumerable<PluginConfigurationOption> GetPluginConfigurationOptions()
        {
            yield return PluginConfigurationHelper.CreateTextBox("pinned", "Pinned themes",
                "Themes always shown first, in this order: <Library>/<theme id>, separated by commas. On home, or on a library's page above the week's draw.",
                "AdminThemePinned");
            yield return PluginConfigurationHelper.CreateNumberBox("seasonalLimit", "Seasonal themes per library",
                "At most this many in-season themes from each library (home: 1, so one Christmas shelf per library).",
                "AdminThemeSeasonalLimit", c_defaultSeasonal, false, null, 0, 10, 1);
            yield return PluginConfigurationHelper.CreateTextBox("seasonalFrom", "Seasonal themes from",
                "On home: the libraries whose seasonal themes show while their dates cover today (names, separated by commas). A library's page always shows its own.",
                "AdminThemeSeasonalFrom");
        }

        public IEnumerable<IHomeScreenSection> CreateInstances(Guid? userId, int instanceCount)
        {
            // What a row of themes shows, in order: the pinned themes, then the seasonal ones whose dates cover today
            // (on a library's page its own; on home those of the libraries named), then, on a library's page only,
            // this week's draw from its other themes. Each instance carries "<library>/<theme id>".
            string? page = PageContext.Library;
            DateTime today = DateTime.UtcNow.Date;
            List<(string Library, Theme Theme)> shown = new List<(string, Theme)>();
            HashSet<string> taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // A library the viewer may not open has no shelves for them, not even their names.
            User? user = userId.HasValue ? m_userManager.GetUserById(userId.Value) : null;
            Dictionary<string, bool> open = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool IsOpen(string lib)
            {
                if (!open.TryGetValue(lib, out bool isOpen))
                {
                    open[lib] = isOpen = user != null && m_libraryManager.OpenLibrary(user, lib) != null;
                }

                return isOpen;
            }

            void Add(string lib, Theme theme)
            {
                if (IsOpen(lib) && taken.Add(lib + "/" + theme.Id))
                {
                    shown.Add((lib, theme));
                }
            }

            foreach ((string lib, string id) in ParseList(HomeScreenSectionPayload.GetEffectiveStringConfig(Section ?? string.Empty, "pinned"))
                .Select(SplitRef).Where(r => r.Library != null).Select(r => (r.Library!, r.Id)))
            {
                Theme? theme = LoadCatalogue(lib)?.Themes.FirstOrDefault(t => t.Id == id);
                if (theme != null)
                {
                    Add(lib, theme);
                }
            }

            IEnumerable<string> seasonalFrom = page != null
                ? new[] { page }
                : ParseList(HomeScreenSectionPayload.GetEffectiveStringConfig(Section ?? string.Empty, "seasonalFrom"));
            int seasonalLimit = HomeScreenSectionPayload.GetEffectiveIntConfig(Section ?? string.Empty, "seasonalLimit", c_defaultSeasonal);
            foreach (string lib in seasonalFrom)
            {
                foreach (Theme theme in (LoadCatalogue(lib)?.Themes ?? new List<Theme>())
                    .Where(t => t.Season != null && t.Season.Covers(today)).Take(seasonalLimit))
                {
                    Add(lib, theme);
                }
            }

            if (page != null)
            {
                // This week's draw: the same for everyone this week, different each week and for each library.
                List<Theme> regular = (LoadCatalogue(page)?.Themes ?? new List<Theme>())
                    .Where(t => t.Season == null && !taken.Contains(page + "/" + t.Id)).ToList();
                int seed = (ISOWeek.GetYear(today) * 100) + ISOWeek.GetWeekOfYear(today);
                seed = unchecked((seed * 397) ^ StableHash(page));
                Random rnd = new Random(seed);
                foreach (Theme theme in regular.OrderBy(t => t.Id, StringComparer.Ordinal).OrderBy(_ => rnd.Next()).Take(instanceCount))
                {
                    Add(page, theme);
                }
            }

            foreach ((string lib, Theme theme) in shown)
            {
                yield return new ThemeSection(m_userManager, m_libraryManager, m_dtoService, m_logger)
                {
                    AdditionalData = lib + "/" + theme.Id,
                    DisplayText = theme.Name
                };
            }
        }

        public QueryResult<BaseItemDto> GetResults(HomeScreenSectionPayload payload, IQueryCollection queryCollection)
        {
            User? user = m_userManager.GetUserById(payload.UserId);
            (string? library, string id) = SplitRef(payload.AdditionalData ?? string.Empty);
            library ??= PageContext.Library;
            Theme? theme = library == null ? null : LoadCatalogue(library)?.Themes.FirstOrDefault(t => t.Id == id);
            // The theme's own library (a pinned theme may come from another page's), by name. The caller chose the name,
            // and the queries below name the library and the films, which Jellyfin doesn't check against the viewer's
            // libraries: this lookup is the check.
            if (user == null || library == null || theme == null || m_libraryManager.OpenLibrary(user, library) is not { } folder)
            {
                return new QueryResult<BaseItemDto>();
            }

            Dictionary<string, Guid> byTmdb = LibraryMap(user, folder.Id);
            Guid[] ids = theme.Films
                .Select(f => byTmdb.TryGetValue(f.Tmdb, out Guid id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToArray();
            if (ids.Length < c_minFilms)
            {
                return new QueryResult<BaseItemDto>();
            }

            DtoOptions dtoOptions = new DtoOptions
            {
                Fields = new List<ItemFields> { ItemFields.PrimaryImageAspectRatio, ItemFields.Path },
                ImageTypeLimit = 1,
                ImageTypes = new List<ImageType> { ImageType.Primary, ImageType.Thumb, ImageType.Backdrop }
            };

            // The map's items were loaded with their ids alone; the row's films are loaded whole (images included),
            // then put back in the catalogue's order.
            Dictionary<Guid, BaseItem> loaded = m_libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                ItemIds = ids,
                DtoOptions = dtoOptions
            }).ToDictionary(i => i.Id);
            List<BaseItem> items = ids.Where(loaded.ContainsKey).Select(id => loaded[id]).ToList();
            return new QueryResult<BaseItemDto>(m_dtoService.GetBaseItemDtos(items, dtoOptions, user));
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

        // The library's films and shows this viewer may see, by TMDb id; rebuilt every 15 minutes, so new additions
        // join their themes within that. The library must be one the viewer may open: this doesn't check.
        private Dictionary<string, Guid> LibraryMap(User user, Guid libraryId)
        {
            if (s_libraryMaps.TryGetValue((user.Id, libraryId), out var cached) && DateTime.UtcNow - cached.Built < TimeSpan.FromMinutes(15))
            {
                return cached.ByTmdb;
            }

            Dictionary<string, Guid> map = new Dictionary<string, Guid>(StringComparer.Ordinal);
            if (m_libraryManager.GetParentItem(libraryId, user.Id) is not Folder folder)
            {
                folder = m_libraryManager.GetUserRootFolder();
            }

            foreach (BaseItem item in folder.GetItems(new InternalItemsQuery(user)
            {
                ParentId = libraryId,
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
                Recursive = true,
                // Jellyfin 12 loads only the fields asked for: without ProviderIds every item comes back without them.
                DtoOptions = new DtoOptions { Fields = new[] { ItemFields.ProviderIds }, EnableImages = false }
            }).Items)
            {
                string? tmdb = item.GetProviderId(MetadataProvider.Tmdb);
                if (!string.IsNullOrEmpty(tmdb))
                {
                    map.TryAdd(tmdb, item.Id);
                }
            }

            s_libraryMaps[(user.Id, libraryId)] = (DateTime.UtcNow, map);
            return map;
        }

        // A library's catalogue, re-read when its file changes. A missing or unreadable file means no theme rows.
        private Catalogue? LoadCatalogue(string library)
        {
            string? dir = HomeScreenSectionsPlugin.Instance?.Configuration?.ThemesDirectory;
            if (string.IsNullOrEmpty(dir) || library.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }

            string path = Path.Combine(dir, library + ".json");
            try
            {
                DateTime written = File.GetLastWriteTimeUtc(path);
                if (s_catalogues.TryGetValue(path, out var cached) && cached.Written == written)
                {
                    return cached.Catalogue;
                }

                if (!File.Exists(path))
                {
                    return null;
                }

                Catalogue catalogue = JsonSerializer.Deserialize<Catalogue>(File.ReadAllText(path)) ?? new Catalogue();
                catalogue.Themes = catalogue.Themes
                    .Where(t => !string.IsNullOrWhiteSpace(t.Id) && !string.IsNullOrWhiteSpace(t.Name) && t.Films.Count > 0)
                    .ToList();
                s_catalogues[path] = (written, catalogue);
                return catalogue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                m_logger.LogWarning(e, "Theme catalogue {Path} unreadable; no theme rows for {Library}", path, library);
                return null;
            }
        }

        // "a, b ,c" -> ["a", "b", "c"], in order, blanks dropped.
        private static List<string> ParseList(string? value)
            => (value ?? string.Empty).Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

        // "<library>/<theme id>" -> (library, id); a bare id has no library (the page's own).
        private static (string? Library, string Id) SplitRef(string value)
        {
            int slash = value.LastIndexOf('/');
            return slash <= 0 ? (null, value.Trim()) : (value[..slash].Trim(), value[(slash + 1)..].Trim());
        }

        private static int StableHash(string s)
        {
            unchecked
            {
                int h = 17;
                foreach (char c in s.ToLowerInvariant())
                {
                    h = (h * 31) + c;
                }

                return h;
            }
        }

        public sealed class Catalogue
        {
            [JsonPropertyName("themes")]
            public List<Theme> Themes { get; set; } = new List<Theme>();
        }

        public sealed class Theme
        {
            [JsonPropertyName("id")]
            public string Id { get; set; } = string.Empty;

            [JsonPropertyName("name")]
            public string Name { get; set; } = string.Empty;

            [JsonPropertyName("blurb")]
            public string? Blurb { get; set; }

            [JsonPropertyName("season")]
            public Season? Season { get; set; }

            [JsonPropertyName("films")]
            public List<Film> Films { get; set; } = new List<Film>();
        }

        public sealed class Film
        {
            [JsonPropertyName("title")]
            public string? Title { get; set; }

            [JsonPropertyName("year")]
            public int? Year { get; set; }

            [JsonPropertyName("tmdb")]
            public string Tmdb { get; set; } = string.Empty;
        }

        /// <summary>A yearly window, "MM-dd" to "MM-dd" inclusive; it may run over the new year.</summary>
        public sealed class Season
        {
            [JsonPropertyName("from")]
            public string From { get; set; } = string.Empty;

            [JsonPropertyName("to")]
            public string To { get; set; } = string.Empty;

            public bool Covers(DateTime day)
            {
                if (!TryParse(From, out int from) || !TryParse(To, out int to))
                {
                    return false;
                }

                int today = (day.Month * 100) + day.Day;
                return from <= to ? today >= from && today <= to : today >= from || today <= to;
            }

            private static bool TryParse(string monthDay, out int value)
            {
                value = 0;
                string[] parts = monthDay.Split('-');
                if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int m)
                    || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int d)
                    || m is < 1 or > 12 || d is < 1 or > 31)
                {
                    return false;
                }

                value = (m * 100) + d;
                return true;
            }
        }
    }
}
