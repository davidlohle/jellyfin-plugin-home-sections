using Jellyfin.Plugin.HomeScreenSections.Library;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

[Collection(PluginInstance.Name)]
public sealed class CatalogueFilesTests(PluginFixture plugin)
{
    [Fact]
    public void An_update_behind_the_links_is_a_new_version()
    {
        ConfigMapDirectory themes = new(plugin.Scratch("themes"));
        themes.Write(("Films.json", "one"), ("Shows.json", "same"));
        string film = Path.Combine(themes.Path, "Films.json");
        (string? file, string all) = (CatalogueFiles.VersionOf(film), CatalogueFiles.VersionOfAll(themes.Path));
        DateTime link = File.GetLastWriteTimeUtc(film);

        themes.Write(("Films.json", "three"), ("Shows.json", "same"));

        Assert.Equal(link, File.GetLastWriteTimeUtc(film)); // what the rule used to compare
        Assert.NotEqual(file, CatalogueFiles.VersionOf(film));
        Assert.NotEqual(all, CatalogueFiles.VersionOfAll(themes.Path));
        Assert.Equal(CatalogueFiles.VersionOf(film), CatalogueFiles.VersionOf(film));
    }

    [Fact]
    public void A_plain_file_is_versioned_too_and_a_removed_one_changes_the_whole()
    {
        string themes = plugin.Scratch("themes");
        string films = Path.Combine(themes, "Films.json");
        File.WriteAllText(films, "one");
        File.WriteAllText(Path.Combine(themes, "Shows.json"), "one");
        string all = CatalogueFiles.VersionOfAll(themes);
        Assert.NotNull(CatalogueFiles.VersionOf(films));

        File.Delete(films);

        Assert.Null(CatalogueFiles.VersionOf(films));
        Assert.NotEqual(all, CatalogueFiles.VersionOfAll(themes));
    }

    [Fact]
    public void A_missing_directory_or_a_dangling_link_is_no_catalogue()
    {
        string themes = plugin.Scratch("themes");
        string dangling = Path.Combine(themes, "Films.json");
        File.CreateSymbolicLink(dangling, "..data/Films.json");

        Assert.Null(CatalogueFiles.VersionOf(dangling));
        Assert.Equal(string.Empty, CatalogueFiles.VersionOfAll(null));
        Assert.Equal(string.Empty, CatalogueFiles.VersionOfAll(Path.Combine(themes, "none")));
    }

    [Fact]
    public void A_loop_of_links_has_a_version_that_changes_when_it_is_mended()
    {
        string themes = plugin.Scratch("themes");
        string film = Path.Combine(themes, "Films.json");
        File.CreateSymbolicLink(film, "Shows.json");
        File.CreateSymbolicLink(Path.Combine(themes, "Shows.json"), "Films.json");
        (string? file, string all) = (CatalogueFiles.VersionOf(film), CatalogueFiles.VersionOfAll(themes));

        File.Delete(film);
        File.WriteAllText(film, "mended");

        Assert.NotNull(file);
        Assert.NotEqual(file, CatalogueFiles.VersionOf(film));
        Assert.NotEqual(all, CatalogueFiles.VersionOfAll(themes));
    }
}
