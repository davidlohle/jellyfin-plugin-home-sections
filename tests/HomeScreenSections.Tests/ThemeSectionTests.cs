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

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

[Collection(PluginInstance.Name)]
public sealed class ThemeSectionTests
{
    private readonly Server _server = new();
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

    private static object[] Films() => [.. Enumerable.Range(1, 8).Select(i => new { tmdb = $"{i}", title = $"Film {i}" })];

    private string?[] Shelves() => [.. NewSection().CreateInstances(_server.Alice.Id, 4).Select(s => s.DisplayText)];

    private ThemeSection NewSection() => new(_server.Users.Proxy, _server.Libraries.Proxy,
        Fake<IDtoService>.Create().Proxy, NullLogger<ThemeSection>.Instance);
}
