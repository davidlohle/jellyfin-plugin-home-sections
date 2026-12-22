using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections;
using Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections.RecentlyAdded;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>
/// A show can be rated above its episodes. Jellyfin's query for the episodes, made as the viewer, then finds them, so a
/// row that goes on to load their show has to do that as the viewer too.
/// </summary>
[Collection(PluginInstance.Name)]
public sealed class ShowRatingTests
{
    private static readonly DateTimeOffset s_now = new(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly PluginFixture _plugin;
    private readonly Server _server = new();
    private readonly List<Episode> _episodes = [];
    private readonly Guid _allowed;
    private readonly Guid _library;

    public ShowRatingTests(PluginFixture plugin)
    {
        _plugin = plugin;
        _allowed = AddShow("Allowed", open: true);
        AddShow("Hidden", open: false);
        ShowLibrary library = new(_episodes) { Id = Guid.NewGuid(), Name = "Shows" };
        _library = _server.Add(library, open: true);
        _server.Libraries
            .On("GetVirtualFolders", _ => new List<VirtualFolderInfo> { new() { Name = "Shows", ItemId = _library.ToString("N", CultureInfo.InvariantCulture), CollectionType = CollectionTypeOptions.tvshows } })
            .On("GetItemsResult", _ => new QueryResult<BaseItem>([library]))
            .On("GetParentItem", _ => library);
    }

    [Fact]
    public void New_Shows_leaves_out_a_show_the_viewers_rating_hides()
    {
        Assert.Equal([_allowed], Row(NewShows(), null));
    }

    [Fact]
    public void New_Shows_leaves_out_an_episode_that_has_no_series()
    {
        _episodes.Add(new Episode { Id = Guid.NewGuid(), ParentIndexNumber = 1, IndexNumber = 1, PremiereDate = s_now.UtcDateTime.AddDays(-1), DateCreated = s_now.UtcDateTime });

        Assert.Equal([_allowed], Row(NewShows(), null));
    }

    private NewShowsSection NewShows()
    {
        _plugin.Save(new PluginConfiguration());
        RecentlyAddedShowsSection shows = new(Fake<IUserViewManager>.Create().Proxy, _server.Users.Proxy, _server.Libraries.Proxy, Dtos(), Fake<IServiceProvider>.Create().Proxy, NullLogger<RecentlyAddedShowsSection>.Instance);
        return new(Fake<IHomeScreenManager>.Create().On("GetSection", _ => shows).Proxy, _server.Users.Proxy, _server.Libraries.Proxy, Dtos(), new FakeTimeProvider(s_now));
    }

    [Fact]
    public void Recently_Added_In_Library_leaves_out_a_show_the_viewers_rating_hides()
    {
        _plugin.Save(new PluginConfiguration
        {
            SectionSettings = [new SectionSettings { SectionId = "RecentlyAddedInLibrary", Enabled = true, PluginConfigurations = [new PluginConfigurationEntry { Key = "groupEpisodes", Value = "true", Type = "boolean" }] }]
        });
        RecentlyAddedInLibrarySection section = new(Fake<IUserViewManager>.Create().Proxy, _server.Users.Proxy, _server.Libraries.Proxy, Dtos(), Fake<IServiceProvider>.Create().Proxy);

        Assert.Equal([_allowed], Row(section, _library.ToString()));
    }

    // Two seasons, each with its first episode, so that both rows show the series.
    private Guid AddShow(string name, bool open)
    {
        Guid show = _server.Add(new Series { Id = Guid.NewGuid(), Name = name }, open);
        for (int season = 1; season <= 2; season++)
        {
            DateTime day = s_now.UtcDateTime.AddDays(-20 + season);
            _episodes.Add(new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = show,
                SeasonId = Guid.NewGuid(),
                SeriesPresentationUniqueKey = name,
                PresentationUniqueKey = $"{name}-{season}",
                ParentIndexNumber = season,
                IndexNumber = 1,
                PremiereDate = day,
                DateCreated = day
            });
        }

        return show;
    }

    private Guid[] Row(IHomeScreenSection section, string? data)
        => [.. section.GetResults(new HomeScreenSectionPayload { UserId = _server.Alice.Id, AdditionalData = data }, new QueryCollection()).Items.Select(i => i.Id)];

    private static IDtoService Dtos() => Fake<IDtoService>.Create().On("GetBaseItemDto", args => new BaseItemDto { Id = ((BaseItem)args[0]!).Id }).Proxy;

    private sealed class ShowLibrary(List<Episode> episodes) : CollectionFolder
    {
        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
            => query.IncludeItemTypes is [BaseItemKind.Season] ? new() : new([.. episodes.OrderByDescending(e => e.DateCreated).Skip(query.StartIndex ?? 0)]);
    }
}
