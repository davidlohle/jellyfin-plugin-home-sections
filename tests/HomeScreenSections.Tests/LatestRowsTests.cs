using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.HomeScreenSections.HomeScreen.Sections.Latest;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>Latest Movies and Latest Shows pick what a query per month would, with a query or two per library.</summary>
[Collection(PluginInstance.Name)]
public sealed class LatestRowsTests
{
    private readonly List<TestLibrary> _all = [];
    private readonly Fake<ILibraryManager> _libraries = Fake<ILibraryManager>.Create();

    public LatestRowsTests(PluginFixture plugin)
    {
        plugin.Save(new Configuration.PluginConfiguration());
        _libraries
            .On("GetVirtualFolders", _ => _all.Select(l => new VirtualFolderInfo { Name = l.Name, ItemId = l.Id.ToString("N", CultureInfo.InvariantCulture), CollectionType = l.Kind }).ToList())
            .On("GetItemsResult", _ => new QueryResult<BaseItem>([.. _all]))
            .On("GetItemById", args => _all.SingleOrDefault(l => l.Id == (Guid)args[0]!))
            .On("GetParentItem", args => _all.Single(l => l.Id == (Guid)args[0]!))
            .On("GetItemList", args => ((InternalItemsQuery)args[0]!).ItemIds.Select(id => (BaseItem)new Series { Id = id }).ToArray());
    }

    [Fact]
    public void Latest_Movies_is_what_a_query_per_month_gave()
    {
        for (int seed = 0; seed < 150; seed++)
        {
            Random random = new(seed);
            Fill(random, CollectionTypeOptions.movies, _ => new Movie { Id = Guid.NewGuid() });

            Assert.Equal(MonthByMonth(16, 1887, films => films.Select(f => (f.Id, f.PremiereDate))), Row(NewMovies()));
            Assert.All(_all, l => Assert.Equal(1, l.Queries));
        }
    }

    [Fact]
    public void Latest_Shows_is_what_a_query_per_month_gave()
    {
        for (int seed = 0; seed < 150; seed++)
        {
            Random random = new(seed);
            Guid[] shows = [.. Enumerable.Range(0, random.Next(1, 60)).Select(_ => Guid.NewGuid())];
            Fill(random, CollectionTypeOptions.tvshows, r => new Episode { Id = Guid.NewGuid(), SeriesId = r.Next(20) == 0 ? Guid.Empty : shows[r.Next(shows.Length)] });

            Assert.Equal(
                MonthByMonth(200, 1925, episodes => episodes.OfType<Episode>().Where(e => !e.IsUnaired && e.SeriesId != Guid.Empty)
                    .GroupBy(e => e.SeriesId).Select(g => (g.Key, g.Max(e => e.PremiereDate))).OrderByDescending(s => s.Item2).Take(16)),
                Row(NewShows()));
            Assert.All(_all, l => Assert.InRange(l.Queries, 1, 4));
        }
    }

    [Fact]
    public void Shows_behind_a_few_busy_ones_are_found_by_reading_further()
    {
        TestLibrary library = Add(CollectionTypeOptions.tvshows);
        Guid[] busy = [Guid.NewGuid(), Guid.NewGuid()];
        Guid[] old = [.. Enumerable.Range(0, 20).Select(_ => Guid.NewGuid())];
        library.Items.AddRange(Enumerable.Range(0, 1000).Select(i => new Episode { Id = Guid.NewGuid(), SeriesId = busy[i % 2], PremiereDate = DateTime.UtcNow.AddDays(-2 - i) }));
        library.Items.AddRange(old.Select((id, i) => new Episode { Id = Guid.NewGuid(), SeriesId = id, PremiereDate = DateTime.UtcNow.AddDays(-1500 - (i * 40)) }));

        Assert.Equal([.. busy, .. old.Take(14)], Row(NewShows()));
        Assert.Equal(3, library.Queries); // 200, 800, 3,200
    }

    [Fact]
    public void A_dozen_films_take_one_query()
    {
        TestLibrary library = Add(CollectionTypeOptions.movies);
        library.Items.AddRange(Enumerable.Range(0, 12).Select(i => new Movie { Id = Guid.NewGuid(), PremiereDate = DateTime.UtcNow.AddYears(-i * 8) }));

        Assert.Equal(library.Items.Select(i => i.Id), Row(NewMovies()));
        Assert.Equal(1, library.Queries);
    }

    [Fact]
    public void Films_a_server_groups_into_collections_are_still_films()
    {
        // Such a server puts a film's collection in its place unless told not to, with the collection's own date or none.
        TestLibrary library = Add(CollectionTypeOptions.movies);
        library.IsGrouped = true;
        library.Items.AddRange(Enumerable.Range(0, 200).Select(i => new Movie { Id = Guid.NewGuid(), PremiereDate = DateTime.UtcNow.AddDays(-1 - i) }));

        Assert.Equal(library.Items.Take(16).Select(i => i.Id), Row(NewMovies()));
        Assert.Equal(1, library.Queries);
    }

    [Fact]
    public void An_empty_library_and_no_library_are_empty_rows()
    {
        Assert.Empty(Row(NewMovies()));
        Assert.Empty(Row(NewShows()));

        TestLibrary films = Add(CollectionTypeOptions.movies);
        Assert.Empty(Row(NewMovies()));
        Assert.Equal(1, films.Queries);

        _all.Clear();
        TestLibrary shows = Add(CollectionTypeOptions.tvshows);
        Assert.Empty(Row(NewShows()));
        Assert.Equal(1, shows.Queries);
    }

    // One to three libraries with few or many items, spread over months or a century, some without a date and some still to come.
    private void Fill(Random random, CollectionTypeOptions kind, Func<Random, BaseItem> create)
    {
        _all.Clear();
        int span = random.GetItems([20, 200, 2000, 40000], 1)[0];
        for (int l = random.Next(1, 4); l > 0; l--)
        {
            TestLibrary library = Add(kind);
            for (int i = random.GetItems([0, 5, 40, 900], 1)[0]; i > 0; i--)
            {
                BaseItem item = create(random);
                // At noon, a day at least from any edge of a month in the walk, or on whole days so that dates tie.
                item.PremiereDate = random.Next(10) == 0 ? null : DateTime.UtcNow.Date.AddDays(10 - random.Next(span)).AddHours(random.Next(2) * 12);
                library.Items.Add(item);
            }
        }
    }

    private TestLibrary Add(CollectionTypeOptions kind)
    {
        TestLibrary library = new() { Id = Guid.NewGuid(), Name = $"Library {_all.Count}", Kind = kind };
        _all.Add(library);
        return library;
    }

    // The row as it was: each month queried in every library until there are 16.
    private Guid[] MonthByMonth(int limit, int stopYear, Func<IEnumerable<BaseItem>, IEnumerable<(Guid Id, DateTime? Date)>> pick)
    {
        List<(Guid Id, DateTime? Date)> picked = [];
        for (DateTime month = DateTime.Now; picked.Count < 16 && month >= new DateTime(stopYear, 1, 1); month = month.AddDays(-30))
        {
            DateTime to = month.ToUniversalTime(), from = month.AddDays(-30).ToUniversalTime();
            picked.AddRange(pick(_all.SelectMany(l => l.Newest().Where(i => i.PremiereDate >= from && i.PremiereDate <= to).Take(limit)))
                .Where(x => picked.All(p => p.Id != x.Id)).ToList());
        }

        return [.. picked.OrderByDescending(p => p.Date).Select(p => p.Id)];
    }

    private static Guid[] Row(IHomeScreenSection section) => [.. section.GetResults(new HomeScreenSectionPayload(), new QueryCollection()).Items.Select(i => i.Id)];

    private LatestMoviesSection NewMovies() => new(Fake<IUserViewManager>.Create().Proxy, NoUser(), _libraries.Proxy, Dtos(), Fake<IServiceProvider>.Create().Proxy);

    private LatestShowsSection NewShows() => new(Fake<IUserViewManager>.Create().Proxy, NoUser(), _libraries.Proxy, Fake<ITVSeriesManager>.Create().Proxy, Dtos(), Fake<IServiceProvider>.Create().Proxy);

    private static IUserManager NoUser() => Fake<IUserManager>.Create().On("GetUserById", _ => null).Proxy;

    private static IDtoService Dtos() => Fake<IDtoService>.Create().On("GetBaseItemDto", args => new BaseItemDto { Id = ((BaseItem)args[0]!).Id }).Proxy;

    private sealed class TestLibrary : CollectionFolder
    {
        public CollectionTypeOptions Kind { get; init; }

        public List<BaseItem> Items { get; } = [];

        /// <summary>The server groups films into collections (EnableGroupingMoviesIntoCollections).</summary>
        public bool IsGrouped { get; set; }

        public int Queries { get; private set; }

        public IEnumerable<BaseItem> Newest() => Items.Where(i => i.PremiereDate != null).OrderByDescending(i => i.PremiereDate);

        // The database, for the one query the rows make.
        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
        {
            Queries++;
            Assert.Equal(Id, query.ParentId);
            Assert.Equal((ItemSortBy.PremiereDate, SortOrder.Descending), Assert.Single(query.OrderBy));
            Assert.False(query.EnableTotalRecordCount);
            DateTime to = query.MaxPremiereDate!.Value.ToUniversalTime();
            DateTime from = query.MinPremiereDate?.ToUniversalTime() ?? DateTime.MinValue;
            IEnumerable<BaseItem> found = Newest().Where(i => i.PremiereDate >= from && i.PremiereDate <= to).Take(query.Limit!.Value);
            return new QueryResult<BaseItem>([.. IsGrouped && query.CollapseBoxSetItems != false ? found.Select(_ => new BoxSet { Id = Guid.NewGuid() }) : found]);
        }
    }
}
