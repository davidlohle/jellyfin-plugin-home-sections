using System.Collections.Concurrent;
using System.Threading.Channels;
using Jellyfin.Extensions;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Data;
using Jellyfin.Plugin.HomeScreenSections.Helpers;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    public class HomeScreenSectionService
    {
        private readonly IServerConfigurationManager m_configurationManager;
        private readonly IHomeScreenManager m_homeScreenManager;
        private readonly ILogger<HomeScreenSectionsPlugin> m_logger;
        private readonly ITranslationManager m_translationManager;
        private readonly UserSectionsDataCache m_dataCache;
        private readonly TimeProvider m_time;
        private readonly IUserManager m_userManager;
        private readonly Lock m_pages = new Lock(); // homelab: held while a page is found, added or forgotten in m_dataCache's maps, which belong together
    
        public HomeScreenSectionService(TimeProvider time, IUserManager userManager, IHomeScreenManager homeScreenManager,
            ILogger<HomeScreenSectionsPlugin> logger, ITranslationManager translationManager,
            UserSectionsDataCache dataCache, IServerConfigurationManager _configurationManager)
        {
            m_time = time;
            m_userManager = userManager;
            m_homeScreenManager = homeScreenManager;
            m_logger = logger;
            m_translationManager = translationManager;
            m_dataCache = dataCache;
            m_configurationManager = _configurationManager;
        }

        public List<HomeScreenSectionInfo>? GetCachedSectionsForUser(Guid userId, string? language, int page, int pageSize, Guid pageHash)
        {
            if (!m_dataCache.Cache.TryGetValue(pageHash, out UserSectionsData? userSectionsData))
            {
                return null;
            }
            
            // Make sure that it's flagged as being used, even if we don't return anything here the page is still active
            // as we've received a request for it.
            userSectionsData.LastAccessed = DateTime.UtcNow;
            if (m_dataCache.PageHashExpiry.TryGetValue(pageHash, out DateTime expiry)) // homelab: it may have been forgotten since
                m_dataCache.PageHashExpiry.TryUpdate(pageHash, m_time.GetUtcNow().UtcDateTime.AddHours(1), expiry); // TODO: In a future update we should make this configurable.
            
            bool isBuilt = userSectionsData.SectionsInProgress.IsEmpty; // homelab: asked before looking at what there is, or a row that finishes in between is neither in progress nor here
            // Check if the userSectionsData has the data we're after
            int[] orderedKeys = userSectionsData.OrderedSections.Keys.OrderBy(x => x).ToArray();

            List<(IHomeScreenSection Section, int ConfiguredOrder)> sectionsToReturn = new List<(IHomeScreenSection, int)>();
            bool isComplete = true;
            for (int i = 0; i < orderedKeys.Length; i++)
            {
                int key = orderedKeys[i];
                int prevKey = i > 0 ? orderedKeys[i - 1] : orderedKeys[i] - 1;

                bool cohesive = (key - prevKey) == 1;
                if (prevKey > 0 && key - prevKey > 1)
                {
                    // If any of the ranges contain both the "key before" and "key after" then we can safely know this is cohesive.
                    if (userSectionsData.OrderIndicesWithoutSections.Any(x => x.Contains(key - 1) && x.Contains(prevKey + 1)))
                    {
                        cohesive = true;
                    }
                }

                if (cohesive)
                {
                    sectionsToReturn.AddRange(userSectionsData.OrderedSections[key].Select(x => (x, key)));
                }
                else
                {
                    isComplete = false;
                    break;
                }
            }
            
            // The whole page's rows, so Auto rows alternate against their real neighbours, then this request's slice.
            List<HomeScreenSectionInfo> laidOut = sectionsToReturn
                .Select(x => SectionToInfo(x.Section, x.ConfiguredOrder, language))
                .ToList();
            ResolveAutoViewModes(laidOut);
            List<HomeScreenSectionInfo> slice = laidOut.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            if ((isComplete && isBuilt) || slice.Count == pageSize)
            {
                return slice;
            }

            // Return nothing if we don't have the complete picture.
            return null;
        }

        private Guid GeneratePageHash(Guid userId)
        {
            Guid pageHash = Guid.NewGuid();
            m_dataCache.PageHashOwnerIds.TryAdd(pageHash, userId);
            m_dataCache.PageHashLibraries.TryAdd(pageHash, PageContext.Library ?? string.Empty);
            m_dataCache.PageHashExpiry.TryAdd(pageHash, m_time.GetUtcNow().UtcDateTime.AddHours(1)); // TODO: In a future update we should make this configurable.
            
            return pageHash;
        }

        public async Task<List<HomeScreenSectionInfo>?> MonitorLiveUpdatedSectionsForUser(Guid userId, string? language, int page, int? pageSize = null, Guid? pageHash = null, CancellationToken cancellationToken = default)
        {
            // Kick off the task to remove the expired "temp" user caches to avoid a memory leak.
            ForgetExpiredPages(); // homelab: everyone's, and all that's kept of them

            PageInputs inputs = PageInputs.Now(m_userManager.GetUserById(userId), m_time);

            // homelab: one request builds a page and the rest wait for it, for a limited time (Data/PageBuild.cs).
            bool isBuilder;
            bool isPartWanted;
            UserSectionsData cache;
            lock (m_pages)
            {
                // If the sections have been requested with a page hash that wasn't generated for this user, generate a new one.
                if (pageHash.HasValue && !DoesPageBelongToUser(pageHash.Value, userId))
                {
                    pageHash = GeneratePageHash(userId);
                }

                isPartWanted = pageHash != null;
                pageHash ??= GetActiveTempPageCacheForUser(userId, inputs) ?? GeneratePageHash(userId);
                cache = m_dataCache.Cache.GetOrAdd(pageHash.Value, _ => new UserSectionsData { UserId = userId, MaxOrderIndex = 0, Inputs = inputs });
                isBuilder = cache.Build.TryBegin();
            }

            Guid hash = pageHash.Value;
            if (isBuilder && isPartWanted)
            {
#pragma warning disable RS0030 // the first rows of a page asked for in parts are returned while the rest are built. BuildPage catches everything and tells the requests waiting for it; there is one per page hash, and it ends with the page
                _ = Task.Run(() => BuildPage(userId, hash, cache), CancellationToken.None);
#pragma warning restore RS0030
            }
            else if (isBuilder && BuildPage(userId, hash, cache))
            {
                int totalSectionCount = cache.OrderedSections.SelectMany(x => x.Value).Count();
                return GetCachedSectionsForUser(userId, language, 1, totalSectionCount, hash);
            }

            // No page size means all of it, not what there is by now.
            await cache.Build.WaitUntil(() => cache.IsInitialised && (pageSize != null || cache.SectionsInProgress.IsEmpty), m_time, cancellationToken);

            // We always wait from the start, if we hit a page that's already cached then we'll just return immediately.
            // If its still in progress then we'll wait for it to finish.
            // homelab: in this order, as a finished row moves from the first to the second.
            int lowestSectionIndex = cache.SectionsInProgress.Keys.Concat(cache.OrderedSections.Keys).DefaultIfEmpty(int.MaxValue).Min();

            for (int i = lowestSectionIndex; i <= cache.MaxOrderIndex; i++)
            {
                if (cache.OrderIndicesWithoutSections.Any(x => x.Contains(i)))
                {
                    continue;
                }
                
                int index = i;
                await cache.Build.WaitUntil(() => !cache.SectionsInProgress.ContainsKey(index), m_time, cancellationToken);
                
                List<HomeScreenSectionInfo>? sections = GetCachedSectionsForUser(userId, language, page, pageSize ?? cache.OrderedSections.SelectMany(x => x.Value).Count(), hash);
                if (sections != null)
                {
                    return sections;
                }
            }
            
            return null;
        }
    
        // homelab: builds a page for the request that began it; false when that failed, which its waiters are told. A page that
        // can't be built is forgotten, so the next visit tries again.
        private bool BuildPage(Guid userId, Guid pageHash, UserSectionsData page)
        {
            try
            {
                using IDisposable access = AccessContext.Enter(page.Inputs?.Access);
                CacheSectionsForUser(userId, page);
                page.Build.Step();
                return true;
            }
#pragma warning disable CA1031 // whatever it is, the requests waiting for the page have to hear of it: each fails with it, and the web client shows Jellyfin's own home
            catch (Exception e)
#pragma warning restore CA1031
            {
                m_logger.LogError(e, "Home Screen Sections: building a page for user {UserId} failed", userId);
                ForgetPage(pageHash);
                page.Build.Fail(e);
                return false;
            }
        }

        private void ForgetPage(Guid pageHash)
        {
            lock (m_pages)
            {
                m_dataCache.PageHashOwnerIds.TryRemove(pageHash, out _);
                m_dataCache.PageHashLibraries.TryRemove(pageHash, out _);
                m_dataCache.PageHashExpiry.TryRemove(pageHash, out _);
                m_dataCache.Cache.TryRemove(pageHash, out _);
            }
        }

        // homelab: into the page its requests are waiting for.
        private void CacheSectionsForUser(Guid userId, UserSectionsData userSectionsData)
        {
            // Home: the sections the viewer (or the admin, where it's locked) enabled. A library's page: its own
            // list's enabled sections; viewers don't choose those.
            SectionSettings[] pageSettings = PageContext.Settings(HomeScreenSectionsPlugin.Instance.Configuration);
            List<IHomeScreenSection> sectionTypes;
            if (PageContext.Library == null)
            {
                ModularHomeUserSettings? settings = m_homeScreenManager.GetUserSettings(userId);
                sectionTypes = m_homeScreenManager.GetSectionTypes().Where(x => settings?.EnabledSections.Contains(x.Section ?? string.Empty) ?? false).ToList();
            }
            else
            {
                HashSet<string> enabled = pageSettings.Where(x => x.Enabled).Select(x => x.SectionId).ToHashSet(StringComparer.Ordinal);
                sectionTypes = m_homeScreenManager.GetSectionTypes().Where(x => enabled.Contains(x.Section ?? string.Empty)).ToList();
            }

            IGrouping<int, SectionSettings>[] groupedOrderedSections = pageSettings
                .Where(x => sectionTypes.Any(t => t.Section == x.SectionId))
                .OrderBy(x => x.OrderIndex)
                .GroupBy(x => x.OrderIndex)
                .ToArray();

            // homelab: here and below, upstream's blocks for a page with a hash: there always is one.
            {
                userSectionsData.MaxOrderIndex = groupedOrderedSections.Select(g => g.Key).DefaultIfEmpty(0).Max();

                foreach (int orderIndex in groupedOrderedSections.Select(x => x.Key).OrderBy(x => x))
                {
                    userSectionsData.SectionsInProgress.TryAdd(orderIndex, true);
                }

                int[] sectionIndices = userSectionsData.SectionsInProgress.Keys.OrderBy(x => x).ToArray();
                for (int i = 1; i < sectionIndices.Length; i++)
                {
                    int prevIndex = sectionIndices[i - 1];
                    int currentIndex = sectionIndices[i];

                    if (currentIndex - prevIndex > 1)
                    {
                        userSectionsData.OrderIndicesWithoutSections.Add(new IntRange()
                        {
                            Start = prevIndex + 1, 
                            End = currentIndex - 1
                        });
                    }
                }

                userSectionsData.IsInitialised = true;
            }
            
            Parallel.ForEach(groupedOrderedSections, orderedSections =>
            {
                // A queue keeps one setting's instances in the order its section made them; several settings' instances
                // interleave and are shuffled below (we want those randomly distributed among each other).
                ConcurrentQueue<IHomeScreenSection?> tmpPluginSections = new ConcurrentQueue<IHomeScreenSection?>();

                // A pool: when a row here sets PoolPick, only that many of the group's rows are built, drawn at random.
                List<SectionSettings> drawn = orderedSections.ToList();
                int pick = drawn.Max(x => x.PoolPick);
                if (pick > 0 && drawn.Count > pick)
                {
                    drawn.Shuffle();
                    drawn = drawn.Take(pick).ToList();
                }

                Parallel.ForEach(drawn, sectionSettings =>
                {
                    IHomeScreenSection? sectionType =
                        sectionTypes.FirstOrDefault(x => x.Section == sectionSettings.SectionId);

                    if (sectionType != null)
                    {
                        int instanceCount = 1;
                        if (sectionType.Limit > 1)
                        {
                            Random rnd = new Random();
                            instanceCount = rnd.Next(sectionSettings.LowerLimit, Math.Max(sectionSettings.LowerLimit, sectionSettings.UpperLimit)); // homelab: a Max below the Min counts as the Min
                        }

                        try
                        {
                            IEnumerable<IHomeScreenSection> instances = sectionType.CreateInstances(userId, instanceCount);

                            foreach (IHomeScreenSection sectionInstance in instances)
                            {
                                tmpPluginSections.Enqueue(sectionInstance);
                            }
                        }
                        catch (Exception e)
                        {
                            // Adding an error log here to stop issues like #128 from completely breaking the home screen.
                            // Whatever this section is won't work, but the rest of the home screen will still work.
                            m_logger.LogError(e, $"An error occurred while creating section instances for user '{userId}' and section '{sectionType.Section}'.");
                        }
                    }
                });

                List<IHomeScreenSection> sectionList = tmpPluginSections.Where(x => x != null).Select(x => x!).ToList();
                // homelab: one setting's instances keep their section's order (a Theme row's seasonal shelves first).
                if (drawn.Count > 1)
                {
                    sectionList.Shuffle();
                }

                {
                    userSectionsData.OrderedSections.TryAdd(orderedSections.Key, sectionList);
                    userSectionsData.SectionsInProgress.Remove(orderedSections.Key, out _);
                    userSectionsData.Build.Step();
                }
            });
        }

        // homelab: an Auto row takes the opposite shape of the row above it (the first row, Landscape's opposite:
        // Portrait); Square and Small count as Portrait and Landscape.
        private static void ResolveAutoViewModes(List<HomeScreenSectionInfo> rows)
        {
            SectionViewMode previous = SectionViewMode.Landscape;
            foreach (HomeScreenSectionInfo row in rows)
            {
                if (row.ViewMode == SectionViewMode.Auto)
                {
                    row.ViewMode = previous == SectionViewMode.Portrait ? SectionViewMode.Landscape : SectionViewMode.Portrait;
                }

                previous = row.ViewMode is SectionViewMode.Portrait or SectionViewMode.Square ? SectionViewMode.Portrait : SectionViewMode.Landscape;
            }
        }

        private HomeScreenSectionInfo SectionToInfo(IHomeScreenSection section, int configuredOrder, string? language)
        {
            HomeScreenSectionInfo info = section.AsInfo();

            info.OrderIndex = configuredOrder;
            info.ViewMode = PageContext.Settings(HomeScreenSectionsPlugin.Instance.Configuration).FirstOrDefault(y => y.SectionId == info.Section)?.ViewMode ?? info.ViewMode ?? SectionViewMode.Landscape;
            
            string title = HomeScreenSectionPayload.GetEffectiveStringConfig(info.Section ?? string.Empty, "title");

            if (!string.IsNullOrWhiteSpace(title))
            {
                info.DisplayText = title.Trim();
            }
            else if (info.DisplayText != null)
            {
                // Fallback to system default language if there's no language provided.
                string? translatedResult = m_translationManager.Translate(info.Section!, language?.Trim() ?? m_configurationManager.Configuration.UICulture, info.DisplayText, section.TranslationMetadata);

                info.DisplayText = translatedResult;
            }
            
            return info;
        }

        // homelab: a minute late, so that a page picked just before it expired isn't gone before it's read.
        private void ForgetExpiredPages()
        {
            DateTime limit = m_time.GetUtcNow().UtcDateTime.AddMinutes(-1);
            foreach ((Guid pageHash, DateTime expiry) in m_dataCache.PageHashExpiry)
            {
                if (expiry < limit)
                {
                    ForgetPage(pageHash);
                }
            }
        }

        private Guid? GetActiveTempPageCacheForUser(Guid userId, PageInputs inputs)
        {
            string library = PageContext.Library ?? string.Empty;
            Guid[] userPageHashes = m_dataCache.PageHashOwnerIds
                .Where(x => x.Value == userId)
                .Where(x => m_dataCache.PageHashLibraries.TryGetValue(x.Key, out string? l) && l == library)
                .Where(x => m_dataCache.Cache.TryGetValue(x.Key, out UserSectionsData? kept) && kept.Inputs == inputs) // homelab: made from what is so now
                .Select(x => x.Key)
                .ToArray();
            Guid[] activePageHashes = m_dataCache.PageHashExpiry
                .Where(x => userPageHashes.Any(y => y == x.Key))
                .Where(x => x.Value > m_time.GetUtcNow().UtcDateTime)
                .OrderByDescending(x => x.Value)
                .Select(x => x.Key)
                .ToArray();

            if (activePageHashes.Length == 0)
            {
                return null;
            }
            
            return activePageHashes.First();
        }
        
        private bool DoesPageBelongToUser(Guid pageHash, Guid userId)
        {
            return m_dataCache.PageHashOwnerIds.TryGetValue(pageHash, out Guid ownerId) && ownerId == userId
                && m_dataCache.PageHashLibraries.TryGetValue(pageHash, out string? library) && library == (PageContext.Library ?? string.Empty);
        }
    }

    public class UserHomeSections
    {
        public Guid PageHash { get; set; }
        public List<HomeScreenSectionInfo> Sections { get; set; } = new List<HomeScreenSectionInfo>();
    }
}
