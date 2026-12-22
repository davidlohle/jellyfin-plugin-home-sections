using Jellyfin.Data;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    /// <summary>
    /// homelab: a minute after Jellyfin starts, builds home and each library page for everyone active in the last 30
    /// days, through the same caches a visit uses, so the first visitor after a restart doesn't wait for every row to
    /// be computed cold. One viewer at a time, in the background; failures are logged.
    /// </summary>
    public sealed class SectionWarmupService : BackgroundService
    {
        private static readonly TimeSpan s_delay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan s_activeWithin = TimeSpan.FromDays(30);

        private readonly HomeScreenSectionService m_sections;
        private readonly SectionResultCache m_cache;
        private readonly IUserManager m_userManager;
        private readonly ILibraryManager m_libraryManager;
        private readonly TimeProvider m_time;
        private readonly ILogger<SectionWarmupService> m_logger;

        public SectionWarmupService(HomeScreenSectionService sections, SectionResultCache cache, IUserManager userManager,
            ILibraryManager libraryManager, TimeProvider time, ILogger<SectionWarmupService> logger)
        {
            m_sections = sections;
            m_cache = cache;
            m_userManager = userManager;
            m_libraryManager = libraryManager;
            m_time = time;
            m_logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.Delay(s_delay, m_time, stoppingToken);
                await Warm(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // shutting down
            }
#pragma warning disable CA1031 // the service's outermost frame: an exception leaving it stops Jellyfin, and without a warm-up the first visit is only slower
            catch (Exception e)
#pragma warning restore CA1031
            {
                m_logger.LogWarning(e, "Home Screen Sections: warming the rows failed");
            }
        }

        private async Task Warm(CancellationToken stop)
        {
            if (HomeScreenSectionsPlugin.Instance?.Configuration is not { Enabled: true } config)
            {
                return;
            }

            DateTime since = m_time.GetUtcNow().UtcDateTime - s_activeWithin;
            User[] users = m_userManager.GetUsers()
                .Where(u => !u.HasPermission(PermissionKind.IsDisabled) && (u.LastActivityDate ?? DateTime.MinValue) > since)
                .ToArray();
            // The library pages, each by its library's id (the id the web client sends).
            List<(string Page, Guid LibraryId)> pages = new List<(string, Guid)>();
            foreach (var folder in m_libraryManager.GetVirtualFolders())
            {
                if (PageContext.FindPage(config, folder.Name) is { } page && Guid.TryParse(folder.ItemId, out Guid id))
                {
                    pages.Add((page.Library, id));
                }
            }

            long began = m_time.GetTimestamp();
            int rows = 0;
            foreach (User user in users)
            {
                rows += await WarmPage(user, null, null, stop);
                foreach ((string page, Guid libraryId) in pages)
                {
                    if (m_libraryManager.OpenLibrary(user, libraryId) != null)
                    {
                        rows += await WarmPage(user, page, libraryId, stop);
                    }
                }
            }

            m_logger.LogInformation("Home Screen Sections: warmed {Rows} rows for {Users} viewers in {Seconds:0.0} s",
                rows, users.Length, m_time.GetElapsedTime(began).TotalSeconds);
        }

        // Home, or a library's page: its layout, then each row on it.
        private async Task<int> WarmPage(User user, string? page, Guid? libraryId, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            using IDisposable scope = PageContext.Enter(page);
            int rows = 0;
            foreach (HomeScreenSectionInfo section in await m_sections.MonitorLiveUpdatedSectionsForUser(user.Id, null, 1, cancellationToken: stop) ?? new List<HomeScreenSectionInfo>())
            {
                stop.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(section.Section))
                {
                    continue;
                }

                try
                {
                    m_cache.Get(section.Section, new HomeScreenSectionPayload { UserId = user.Id, AdditionalData = section.AdditionalData, LibraryId = libraryId }, null);
                    rows++;
                }
#pragma warning disable CA1031 // one row of many: its first visitor builds it, the rest are still warmed
                catch (Exception e)
#pragma warning restore CA1031
                {
                    m_logger.LogWarning(e, "Home Screen Sections: couldn't warm {Section} for user {User}", section.Section, user.Id);
                }
            }

            return rows;
        }
    }
}
