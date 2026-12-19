using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    /// <summary>
    /// homelab: a minute after Jellyfin starts, builds home and each library page for everyone active in the last 30
    /// days, through the same caches a visit uses, so the first visitor after a restart doesn't wait for every row to
    /// be computed cold (3-4 s on home, 2026-12-19). One viewer at a time, in the background; failures are logged.
    /// </summary>
    public class SectionWarmupService : IHostedService, IDisposable
    {
        private static readonly TimeSpan s_delay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan s_activeWithin = TimeSpan.FromDays(30);

        private readonly HomeScreenSectionService m_sections;
        private readonly IHomeScreenManager m_homeScreenManager;
        private readonly SectionResultCache m_cache;
        private readonly IUserManager m_userManager;
        private readonly ILibraryManager m_libraryManager;
        private readonly ILogger<SectionWarmupService> m_logger;
        private CancellationTokenSource? m_stop;

        public SectionWarmupService(HomeScreenSectionService sections, IHomeScreenManager homeScreenManager, SectionResultCache cache,
            IUserManager userManager, ILibraryManager libraryManager, ILogger<SectionWarmupService> logger)
        {
            m_sections = sections;
            m_homeScreenManager = homeScreenManager;
            m_cache = cache;
            m_userManager = userManager;
            m_libraryManager = libraryManager;
            m_logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            m_stop = new CancellationTokenSource();
            CancellationToken stop = m_stop.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(s_delay, stop).ConfigureAwait(false);
                    Warm(stop);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
                    m_logger.LogWarning(e, "Home Screen Sections: warming the rows failed");
                }
            }, stop);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            m_stop?.Cancel();
            return Task.CompletedTask;
        }

        public void Dispose() => m_stop?.Dispose();

        private void Warm(CancellationToken stop)
        {
            if (HomeScreenSectionsPlugin.Instance?.Configuration is not { Enabled: true } config)
            {
                return;
            }

            DateTime since = DateTime.UtcNow - s_activeWithin;
            User[] users = m_userManager.GetUsers()
                .Where(u => !u.HasPermission(PermissionKind.IsDisabled) && (u.LastActivityDate ?? DateTime.MinValue) > since)
                .ToArray();
            // Home, then each library page by its library's id (the id the web client sends).
            List<(string? Page, Guid? LibraryId)> pages = new List<(string?, Guid?)> { (null, null) };
            foreach (var folder in m_libraryManager.GetVirtualFolders())
            {
                if (PageContext.FindPage(config, folder.Name) is { } page && Guid.TryParse(folder.ItemId, out Guid id))
                {
                    pages.Add((page.Library, id));
                }
            }

            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            int rows = 0;
            foreach (User user in users)
            {
                foreach ((string? page, Guid? libraryId) in pages)
                {
                    stop.ThrowIfCancellationRequested();
                    using IDisposable scope = PageContext.Enter(page);
                    List<HomeScreenSectionInfo>? sections = m_sections.MonitorLiveUpdatedSectionsForUser(user.Id, null, 1);
                    foreach (HomeScreenSectionInfo section in sections ?? new List<HomeScreenSectionInfo>())
                    {
                        if (string.IsNullOrEmpty(section.Section))
                        {
                            continue;
                        }

                        HomeScreenSectionPayload payload = new HomeScreenSectionPayload
                        {
                            UserId = user.Id,
                            AdditionalData = section.AdditionalData,
                            LibraryId = libraryId
                        };
                        try
                        {
                            string key = SectionResultCache.Key(user.Id, section.Section, section.AdditionalData, null);
                            m_cache.GetOrCompute(user.Id, section.Section, key, () => m_homeScreenManager.InvokeResultsDelegate(section.Section, payload, new QueryCollection()));
                            rows++;
                        }
                        catch (Exception e)
                        {
                            m_logger.LogWarning(e, "Home Screen Sections: couldn't warm {Section} for {User}", section.Section, user.Username);
                        }
                    }
                }
            }

            m_logger.LogInformation("Home Screen Sections: warmed {Rows} rows on {Pages} pages for {Users} viewers in {Seconds:0.0} s",
                rows, pages.Count, users.Length, clock.Elapsed.TotalSeconds);
        }
    }
}
