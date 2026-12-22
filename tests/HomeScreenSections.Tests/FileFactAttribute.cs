namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>A test of a file or directory outside this repository, named by an environment variable; skipped without it.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FileFactAttribute : FactAttribute
{
    public FileFactAttribute(string variable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)))
        {
            Skip = $"{variable} isn't set";
        }
    }

    public static string Path(string variable) => Environment.GetEnvironmentVariable(variable)!;
}
