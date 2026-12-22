using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

public sealed class ScheduledTaskTests
{
    [Fact]
    public void Jellyfin_finds_no_task_that_downloads_wording()
    {
        // As Jellyfin looks for them (ApplicationHost.GetTypes).
        string[] tasks = [.. typeof(HomeScreenSectionsPlugin).Assembly.GetExportedTypes()
            .Where(t => t.IsClass && !t.IsAbstract && !t.IsGenericType && t.IsAssignableTo(typeof(IScheduledTask)))
            .Select(t => t.Name).Order(StringComparer.Ordinal)];

        Assert.Equal(["ImageCacheCleanupTask", "StartupService"], tasks);
    }
}
