using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections;
using Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections.Latest;
using Jellyfin.Plugin.HomeScreenSections.JellyfinVersionSpecific;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using Jellyfin.Plugin.HomeScreenSections.Services;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

[Collection(PluginInstance.Name)]
public sealed class ItemsByIdTests
{
    private readonly User _alice = new("alice", "auth", "reset") { Id = Guid.NewGuid() };
    private readonly Fake<ILibraryManager> _libraries = Fake<ILibraryManager>.Create();

    public ItemsByIdTests(PluginFixture plugin) => plugin.Save(new Configuration.PluginConfiguration());

    public static TheoryData<string> Rows => ["Collections", "HiddenGems", "FinishTheseCollections", "WatchAgain", "LatestShows"];

    [Theory]
    [MemberData(nameof(Rows))]
    public void A_row_with_nothing_to_show_loads_nothing(string row)
    {
        // No library to pick from, so no ids. GetItemList isn't answered: asking for no ids fails the test.
        _libraries.On("GetVirtualFolders", _ => new List<VirtualFolderInfo>()).On("GetItemsResult", _ => new QueryResult<BaseItem>());

        QueryResult<BaseItemDto> result = Section(row).GetResults(new HomeScreenSectionPayload { UserId = _alice.Id }, new QueryCollection());

        Assert.Empty(result.Items);
    }

    [Fact]
    public void Items_come_in_the_order_of_their_ids_for_this_viewer_without_those_that_are_gone()
    {
        Movie[] films = [.. Enumerable.Range(0, 4).Select(_ => new Movie { Id = Guid.NewGuid() })];
        InternalItemsQuery? query = null;
        _libraries.On("GetItemList", args =>
        {
            query = (InternalItemsQuery)args[0]!;
            return new BaseItem[] { films[2], films[0], films[3] };
        });
        Guid[] ids = [films[3].Id, films[1].Id, films[0].Id, films[2].Id];
        DtoOptions options = new();

        Assert.Equal([films[3], films[0], films[2]], _libraries.Proxy.GetItemsInOrder(_alice, ids, options));
        Assert.Equal(ids, query!.ItemIds);
        Assert.Same(_alice, query.User);
        Assert.Same(options, query.DtoOptions);
    }

    private IHomeScreenSection Section(string row)
    {
        IUserManager users = Fake<IUserManager>.Create().On("GetUserById", _ => _alice).Proxy;
        IUserDataManager userData = Fake<IUserDataManager>.Create().Proxy;
        IDtoService dtos = Fake<IDtoService>.Create().On("GetBaseItemDtos", args => ((IEnumerable<BaseItem>)args[0]!).Select(i => new BaseItemDto { Id = i.Id }).ToArray()).Proxy;
        ITVSeriesManager series = Fake<ITVSeriesManager>.Create().Proxy;
        IUserViewManager views = Fake<IUserViewManager>.Create().Proxy;
        ICollectionManager collections = Fake<ICollectionManager>.Create().Proxy;
        PerUserComputedStatsCache statistics = new(userData, NullLogger<PerUserComputedStatsCache>.Instance, TimeProvider.System, users);
        return row switch
        {
            "Collections" => new CollectionsSection(users, dtos, _libraries.Proxy),
            "HiddenGems" => new HiddenGemsSection(users, dtos, _libraries.Proxy, statistics),
            "FinishTheseCollections" => new FinishTheseCollectionsSection(users, dtos, _libraries.Proxy, userData, statistics),
            "WatchAgain" => new WatchAgainSection(collections, users, dtos, userData, series, _libraries.Proxy, new CollectionManagerProxy(collections), views, statistics),
            "LatestShows" => new LatestShowsSection(views, users, _libraries.Proxy, series, dtos, Fake<IServiceProvider>.Create().Proxy),
            _ => throw new ArgumentOutOfRangeException(nameof(row))
        };
    }
}
