using System.Text.Json;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

[Collection(PluginInstance.Name)]
public sealed class ThemeCatalogueTests(PluginFixture plugin)
{
    private const string Good = """{"id": "good", "name": "Good", "films": [{"tmdb": "1"}]}""";

    private readonly FakeTimeProvider _time = new();
    private readonly RecordingLogger<ThemeCatalogues> _log = new();

    [Theory]
    [InlineData("""{"id": "x", "name": "X", "films": null}""")]
    [InlineData("""{"id": "x", "name": "X"}""")]
    [InlineData("""{"id": "x", "name": "X", "films": []}""")]
    [InlineData("""{"id": "x", "name": "X", "films": {"tmdb": "1"}}""")]
    [InlineData("""{"id": "x", "name": "X", "films": [{"tmdb": true}]}""")]
    [InlineData("""{"id": "x", "name": "X", "films": [{"tmdb": 1.5}]}""")]
    [InlineData("""{"id": "x", "name": "X", "season": {"from": null, "to": "01-01"}, "films": [{"tmdb": "1"}]}""")]
    [InlineData("""{"id": "x", "name": "X", "season": "winter", "films": [{"tmdb": "1"}]}""")]
    [InlineData("""{"id": "x", "name": null, "films": [{"tmdb": "1"}]}""")]
    [InlineData("""{"id": "x", "films": [{"tmdb": "1"}]}""")]
    [InlineData("""{"id": 7, "name": "X", "films": [{"tmdb": "1"}]}""")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    public void A_bad_theme_is_left_out_alone_and_named(string bad)
    {
        ThemeCatalogue catalogue = ThemeCatalogue.Parse($$"""{"themes": [{{bad}}, {{Good}}]}""");

        Assert.Equal("good", Assert.Single(catalogue.Themes).Id);
        Assert.StartsWith(bad.Contains("\"x\"", StringComparison.Ordinal) ? "theme x left out" : "theme number 1 left out", Assert.Single(catalogue.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void A_number_a_comment_and_a_trailing_comma_are_fine()
    {
        ThemeCatalogue catalogue = ThemeCatalogue.Parse("""
            {
              // edited by hand
              "themes": [
                {"id": "a", "name": "A", "blurb": 1, "films": [{"tmdb": 603, "title": 7, "year": "1999"}, {"tmdb": "604"}, {"tmdb": null}, {}, null],},
              ],
            }
            """);

        Assert.Equal(["603", "604", null, null, null], Assert.Single(catalogue.Themes).Films.Select(f => f?.Tmdb));
        Assert.Empty(catalogue.Problems);
    }

    [Fact]
    public void Dates_that_are_not_dates_keep_the_theme_out_of_season_and_say_so()
    {
        ThemeCatalogue catalogue = ThemeCatalogue.Parse("""{"themes": [{"id": "x", "name": "X", "season": {"from": "Dec 1", "to": "12-31"}, "films": [{"tmdb": "1"}]}]}""");

        Assert.False(Assert.Single(catalogue.Themes).Season!.Covers(new DateTime(2026, 12, 5)));
        Assert.Contains("never in season", Assert.Single(catalogue.Problems), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"themes": null}""")]
    [InlineData("""{"Themes": []}""")]
    public void A_file_without_a_list_of_themes_is_logged_once_and_read_again_when_it_changes(string text)
    {
        ConfigMapDirectory themes = NewThemes(("Films.json", text));
        ThemeCatalogues catalogues = new(_time, _log);

        Assert.Null(catalogues.Find("Films"));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Null(catalogues.Find("Films"));
        Assert.Single(_log.Entries);

        themes.Write(("Films.json", $$"""{"themes": [{{Good}}]}"""));

        Assert.Single(catalogues.Find("Films")!.Themes);
        Assert.Same(catalogues.Find("Films"), catalogues.Find("Films"));
        Assert.Single(_log.Entries);
    }

    [Fact]
    public void A_library_without_a_catalogue_or_a_name_that_leaves_the_directory_has_none()
    {
        NewThemes(("Films.json", $$"""{"themes": [{{Good}}]}"""));
        ThemeCatalogues catalogues = new(_time, _log);

        Assert.Null(catalogues.Find("Shows"));
        Assert.Null(catalogues.Find("../Films"));
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public void What_is_wrong_with_a_theme_is_logged_once()
    {
        NewThemes(("Films.json", $$"""{"themes": [{"id": "x", "name": "X"}, {{Good}}]}"""));
        ThemeCatalogues catalogues = new(_time, _log);

        Assert.Single(catalogues.Find("Films")!.Themes);
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Single(catalogues.Find("Films")!.Themes);

        Assert.Contains("theme x left out", Assert.Single(_log.Entries).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("a loop of links")]
    [InlineData("closed")]
    [InlineData("a file that is a loop of links")]
    public void A_directory_that_cannot_be_used_means_no_themes_and_one_error_until_it_can(string problem)
    {
        string themes = Path.Combine(plugin.Scratch("themes"), "themes");
        if (problem == "a loop of links")
        {
            Directory.CreateSymbolicLink(themes, themes + "2");
            Directory.CreateSymbolicLink(themes + "2", themes);
        }
        else if (problem != "missing")
        {
            Directory.CreateDirectory(themes);
            File.CreateSymbolicLink(Path.Combine(themes, "Films.json"), "Other.json");
            File.CreateSymbolicLink(Path.Combine(themes, "Other.json"), "Films.json");
            if (problem == "closed" && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(themes, UnixFileMode.UserExecute); // no obstacle to root, for whom this is the next case
            }
        }

        plugin.Save(new PluginConfiguration { ThemesDirectory = themes, SectionSettings = [new SectionSettings { SectionId = "Theme", Enabled = true, OrderIndex = 1 }] });
        ThemeCatalogues catalogues = new(_time, _log);

        for (int visit = 0; visit < 3; visit++)
        {
            Assert.Null(catalogues.Find("Films"));
            Assert.NotNull(CatalogueFiles.VersionOfAll(themes)); // what a page asks of the same files
            _time.Advance(TimeSpan.FromMinutes(2));
        }

        (LogLevel level, _, Exception? why) = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.NotNull(why);

        if (problem == "closed" && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(themes, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (File.Exists(themes) || new FileInfo(themes).LinkTarget != null)
        {
            File.Delete(themes);
        }

        Directory.CreateDirectory(themes);
        File.Delete(Path.Combine(themes, "Films.json"));
        File.WriteAllText(Path.Combine(themes, "Films.json"), $$"""{"themes": [{{Good}}]}""");
        Assert.Single(catalogues.Find("Films")!.Themes);
        Assert.Single(_log.Entries);
    }

    [Fact]
    public void A_directory_that_breaks_again_is_an_error_again()
    {
        string themes = Path.Combine(plugin.Scratch("themes"), "themes");
        plugin.Save(new PluginConfiguration { ThemesDirectory = themes });
        ThemeCatalogues catalogues = new(_time, _log);
        Assert.Null(catalogues.Find("Films"));
        Directory.CreateDirectory(themes);
        Assert.Null(catalogues.Find("Films")); // mended, though it has no catalogue
        Assert.Single(_log.Entries);

        Directory.Delete(themes);

        Assert.Null(catalogues.Find("Films"));
        Assert.Null(catalogues.Find("Films"));
        Assert.Equal(2, _log.Entries.Count);
    }

    [Fact]
    public void An_unreadable_file_is_tried_again_after_a_minute()
    {
        string themes = plugin.Scratch("themes");
        plugin.Save(new PluginConfiguration { ThemesDirectory = themes });
        string film = Path.Combine(themes, "Films.json");
        File.WriteAllText(film, $$"""{"themes": [{{Good}}]}""");
        ThemeCatalogues catalogues = new(_time, _log);

        using (File.Open(film, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(catalogues.Find("Films"));
            Assert.Null(catalogues.Find("Films"));
            Assert.Single(_log.Entries);
        }

        Assert.Null(catalogues.Find("Films"));
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Single(catalogues.Find("Films")!.Themes);
    }

    /// <summary>HSS_THEMES_DIR: a deployment's catalogues, which stay out of this repository.</summary>
    [FileFact("HSS_THEMES_DIR")]
    public void The_deployed_catalogues_load_whole()
    {
        string[] files = Directory.GetFiles(FileFactAttribute.Path("HSS_THEMES_DIR"), "*.json");
        Assert.NotEmpty(files);
        Assert.All(files, file =>
        {
            string text = File.ReadAllText(file);
            using JsonDocument raw = JsonDocument.Parse(text);
            JsonElement[] themes = [.. raw.RootElement.GetProperty("themes").EnumerateArray()];

            ThemeCatalogue catalogue = ThemeCatalogue.Parse(text);

            Assert.Empty(catalogue.Problems);
            Assert.Equal(
                themes.Select(t => (t.GetProperty("id").GetString(), t.GetProperty("name").GetString(), string.Join(',', t.GetProperty("films").EnumerateArray().Select(f => f.GetProperty("tmdb").GetString())))),
                catalogue.Themes.Select(t => ((string?)t.Id, (string?)t.Name, string.Join(',', t.Films.Select(f => f?.Tmdb)))));
        });
    }

    private ConfigMapDirectory NewThemes(params (string Name, string Text)[] files)
    {
        ConfigMapDirectory themes = new(plugin.Scratch("themes"));
        themes.Write(files);
        plugin.Save(new PluginConfiguration { ThemesDirectory = themes.Path });
        return themes;
    }
}

/// <summary>Keeps what was logged.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Entries.Add((logLevel, formatter(state, exception), exception));
}
