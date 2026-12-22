using System.Text.Json;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

[Collection(PluginInstance.Name)]
public sealed class ThemeSectionTests
{
    private readonly Server _server = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly string _themes;

    public ThemeSectionTests(PluginFixture plugin)
    {
        _themes = plugin.Scratch("themes");
        plugin.Save(new PluginConfiguration
        {
            Enabled = true,
            ThemesDirectory = _themes,
            SectionSettings =
            [
                new SectionSettings
                {
                    SectionId = "Theme",
                    PluginConfigurations =
                    [
                        new PluginConfigurationEntry { Key = "pinned", Value = "Films/pinned", Type = "string" },
                        new PluginConfigurationEntry { Key = "seasonalFrom", Value = "Films,Kids", Type = "string" }
                    ]
                }
            ],
            LibraryPages = [new LibraryPage { Library = "Films" }, new LibraryPage { Library = "Kids" }]
        });
        foreach (string library in (string[])["Films", "Kids"])
        {
            File.WriteAllText(Path.Combine(_themes, library + ".json"), JsonSerializer.Serialize(new
            {
                themes = new object[]
                {
                    new { id = "pinned", name = library + " Pinned", films = Films() },
                    new { id = "always", name = library + " Season", season = new { from = "01-01", to = "12-31" }, films = Films() },
                    new { id = "regular", name = library + " Regular", films = Films() }
                }
            }));
        }
    }

    [Fact]
    public void A_denied_librarys_shelves_are_not_listed_on_home()
    {
        _server.AddLibrary("Films", open: false);
        _server.AddLibrary("Kids", open: true);

        Assert.Equal(["Kids Season"], Shelves());
    }

    [Fact]
    public void An_open_librarys_shelves_are_listed_pinned_first()
    {
        _server.AddLibrary("Films", open: true);
        _server.AddLibrary("Kids", open: true);

        Assert.Equal(["Films Pinned", "Films Season", "Kids Season"], Shelves());
    }

    [Fact]
    public void A_denied_librarys_page_has_no_shelves()
    {
        _server.AddLibrary("Films", open: false);

        using (PageContext.Enter("Films"))
        {
            Assert.Empty(Shelves());
        }
    }

    [Fact]
    public void A_denied_librarys_shelf_is_empty_when_asked_for_by_name()
    {
        // The library manager refuses every query it isn't set up for: an answer here means none was made.
        _server.AddLibrary("Films", open: false);

        QueryResult<BaseItemDto> row = NewSection().GetResults(
            new HomeScreenSectionPayload { UserId = _server.Alice.Id, AdditionalData = "Films/pinned" }, new QueryCollection());

        Assert.Empty(row.Items);
    }

    [Fact]
    public void One_bad_theme_leaves_the_other_shelves_and_the_other_librarys()
    {
        _server.AddLibrary("Films", open: true);
        _server.AddLibrary("Kids", open: true);
        File.WriteAllText(Path.Combine(_themes, "Films.json"), """
            {"themes": [
                {"id": "bad", "name": "Bad", "season": {"from": null, "to": "12-31"}, "films": [{"tmdb": "1"}]},
                {"id": "always", "name": "Films Season", "season": {"from": "01-01", "to": "12-31"}, "films": [{"tmdb": 603}]}
            ]}
            """);

        Assert.Equal(["Films Season", "Kids Season"], Shelves());
    }

    [Fact]
    public void The_day_is_utcs_wherever_the_server_is()
    {
        _server.AddLibrary("Films", open: true);
        File.WriteAllText(Path.Combine(_themes, "Films.json"), JsonSerializer.Serialize(new
        {
            themes = new[] { new { id = "winter", name = "Winter", season = (object?)new { from = "12-20", to = "01-05" }, films = Films() } }
        }));
        _time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("ahead", TimeSpan.FromHours(10), "ahead", "ahead"));
        _time.SetUtcNow(new DateTimeOffset(2026, 12, 19, 20, 0, 0, TimeSpan.Zero)); // the 20th already, there
        Assert.Empty(Shelves());

        _time.SetUtcNow(new DateTimeOffset(2027, 1, 5, 20, 0, 0, TimeSpan.Zero)); // the 6th there

        Assert.Equal(["Winter"], Shelves());
    }

    [Fact]
    public void The_weeks_draw_is_the_same_all_week_and_seasonal_shelves_follow_their_dates()
    {
        _server.AddLibrary("Films", open: true);
        File.WriteAllText(Path.Combine(_themes, "Films.json"), JsonSerializer.Serialize(new
        {
            themes = Enumerable.Range(0, 30).Select(i => new { id = $"t{i}", name = $"T{i}", season = (object?)null, films = Films() })
                .Append(new { id = "winter", name = "Winter", season = (object?)new { from = "12-20", to = "01-05" }, films = Films() })
        }));
        using IDisposable page = PageContext.Enter("Films");
        _time.SetUtcNow(new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero)); // a Monday
        string?[] monday = Shelves();
        _time.SetUtcNow(new DateTimeOffset(2027, 1, 3, 23, 0, 0, TimeSpan.Zero)); // the same ISO week's Sunday

        Assert.Equal(monday, Shelves());
        Assert.Equal("Winter", monday[0]);
        Assert.Equal(5, monday.Length);
        _time.SetUtcNow(new DateTimeOffset(2027, 1, 6, 0, 0, 0, TimeSpan.Zero));
        Assert.DoesNotContain("Winter", Shelves());
        Assert.NotEqual(monday[1..], Shelves());
    }

    private static object[] Films() => [.. Enumerable.Range(1, 8).Select(i => new { tmdb = $"{i}", title = $"Film {i}" })];

    private string?[] Shelves() => [.. NewSection().CreateInstances(_server.Alice.Id, 4).Select(s => s.DisplayText)];

    private ThemeSection NewSection() => new(_server.Users.Proxy, _server.Libraries.Proxy,
        Fake<IDtoService>.Create().Proxy, new ThemeCatalogues(_time, NullLogger<ThemeCatalogues>.Instance), _time);
}
