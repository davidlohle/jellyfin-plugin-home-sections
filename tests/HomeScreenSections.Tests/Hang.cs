namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>Waits that fail instead of stalling a run, in real time whatever the test's own clock says.</summary>
internal static class Hang
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public static Task OrHang(this Task task) => task.WaitAsync(Limit, TimeProvider.System);

    public static Task<T> OrHang<T>(this Task<T> task) => task.WaitAsync(Limit, TimeProvider.System);

    /// <summary>Waits a moment for it, for a loop that looks again.</summary>
    public static async Task Briefly(this Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(100), TimeProvider.System);
        }
        catch (TimeoutException)
        {
            // not yet
        }
    }
}
