using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections.RecentlyAdded;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>Recently Added Shows picks what dating every show would, without doing so.</summary>
public sealed class RecentlyAddedShowsTests
{
    private static readonly DateTimeOffset s_now = new(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly List<Series> _shows = [];
    private readonly List<Episode> _episodes = [];
    private readonly ShowsLibrary _library;
    private readonly RecentlyAddedShowsSection _section;
    private int _showQueries;
    private int _episodeReads;

    public RecentlyAddedShowsTests()
    {
        _library = new ShowsLibrary(_shows) { Id = Guid.NewGuid(), Name = "Shows" };
        Fake<ILibraryManager> libraries = Fake<ILibraryManager>.Create()
            .On("GetParentItem", _ => _library)
            .On("GetItemList", args => Query((InternalItemsQuery)args[0]!, args.Length > 1 ? args[1] as List<BaseItem> : null));
        Fake<IServiceProvider> services = Fake<IServiceProvider>.Create()
            .On("GetService", args => (Type)args[0]! == typeof(TimeProvider) ? new FakeTimeProvider(s_now) : null);
        _section = new RecentlyAddedShowsSection(Fake<IUserViewManager>.Create().Proxy, Fake<IUserManager>.Create().Proxy, libraries.Proxy,
            Fake<IDtoService>.Create().Proxy, services.Proxy, NullLogger<RecentlyAddedShowsSection>.Instance);
    }

    [Fact]
    public void Picks_the_same_shows_in_the_same_order_as_dating_every_one()
    {
        for (int seed = 0; seed < 300; seed++)
        {
            Random random = new(seed);
            _shows.Clear();
            _episodes.Clear();
            int shows = random.Next(20, 90);
            int span = random.GetItems([3, 40, 300, 3000], 1)[0];
            for (int s = 0; s < shows; s++)
            {
                // Whole days, so that dates tie; some shows have no episodes, some are newer than all of theirs.
                AddShow(random.Next(0, span * 2), [.. Enumerable.Range(0, random.Next(4) == 0 ? 0 : random.Next(1, 30)).Select(_ => random.Next(0, span))]);
            }

            Assert.Equal(DatingEveryShow(), Row());
        }
    }

    [Fact]
    public void A_busy_library_dates_only_the_shows_in_the_running()
    {
        for (int s = 0; s < 500; s++)
        {
            AddShow(2000, [s, s + 7, s + 14]);
        }

        Assert.Equal(DatingEveryShow(), Row());
        Assert.Equal(16, _showQueries);
        Assert.InRange(_episodeReads, 1, 2);
    }

    [Fact]
    public void A_library_where_little_was_added_lately_does_not_date_every_show()
    {
        for (int s = 0; s < 500; s++)
        {
            AddShow(3000, s < 5 ? [s] : [900 + s]);
        }

        Assert.Equal(DatingEveryShow(), Row());
        Assert.Equal(16, _showQueries);
        Assert.InRange(_episodeReads, 1, 4);
    }

    [Fact]
    public void Shows_without_episodes_sort_by_their_own_date()
    {
        for (int s = 0; s < 40; s++)
        {
            AddShow(s, []);
        }

        Assert.Equal(DatingEveryShow(), Row());
    }

    [Fact]
    public void Only_the_rows_own_libraries_are_read()
    {
        for (int s = 0; s < 40; s++)
        {
            AddShow(100, [s]);
        }

        Row(); // Query() refuses a read of episodes that isn't of this library
        Assert.True(_episodeReads > 0);
    }

    private void AddShow(int addedDaysAgo, int[] episodesDaysAgo)
    {
        string key = $"show-{_shows.Count.ToString(CultureInfo.InvariantCulture)}";
        _shows.Add(new Series { Id = Guid.NewGuid(), Name = key, PresentationUniqueKey = key, DateCreated = DaysAgo(addedDaysAgo) });
        _episodes.AddRange(episodesDaysAgo.Select(d => new Episode { Id = Guid.NewGuid(), SeriesPresentationUniqueKey = key, DateCreated = DaysAgo(d) }));
    }

    private static DateTime DaysAgo(int days) => s_now.UtcDateTime.AddDays(-days);

    private string[] DatingEveryShow() =>
        [.. _shows
            .Select(s => (s.Name, Date: _episodes.Where(e => e.SeriesPresentationUniqueKey == s.PresentationUniqueKey).Select(e => (DateTime?)e.DateCreated).Max() ?? s.DateCreated))
            .OrderByDescending(s => s.Date).Take(16).Select(s => s.Name)];

    private string[] Row()
    {
        VirtualFolderInfo[] folders = [new VirtualFolderInfo { Name = "Shows", ItemId = _library.Id.ToString() }];
        return [.. _section.GetDatedItems(null, new DtoOptions(), folders, null, new HomeScreenSectionPayload()).Select(x => x.Item.Name)];
    }

    // The database, for the two queries the row makes.
    private BaseItem[] Query(InternalItemsQuery query, List<BaseItem>? parents)
    {
        Assert.Equal([BaseItemKind.Episode], query.IncludeItemTypes);
        IEnumerable<Episode> found = _episodes.Where(e => query.MinDateCreated is not { } oldest || e.DateCreated >= oldest);
        if (query.SeriesPresentationUniqueKey is { } show)
        {
            _showQueries++;
            found = found.Where(e => e.SeriesPresentationUniqueKey == show);
        }
        else
        {
            _episodeReads++;
            Assert.Same(_library, Assert.Single(parents!));
        }

        return [.. found.OrderByDescending(e => e.DateCreated).Take(query.Limit!.Value)];
    }

    private sealed class ShowsLibrary(List<Series> shows) : CollectionFolder
    {
        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query) => new([.. shows]);
    }
}
