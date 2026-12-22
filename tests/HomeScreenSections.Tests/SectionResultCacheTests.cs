using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using Jellyfin.Plugin.HomeScreenSections.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

[Collection(PluginInstance.Name)]
public sealed class SectionResultCacheTests : IDisposable
{
    private static readonly string[] s_registered = ["Row", "ContinueWatching", "WatchAgain", "NextUp", "Theme"];
    private readonly PluginFixture _plugin;
    private readonly Server _server = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly Fake<IUserDataManager> _userData = Fake<IUserDataManager>.Create();
    private readonly PerUserComputedStatsCache _statistics;
    private readonly SectionResultCache _cache;
    private int _built;
    private Action<int> _whileBuilding = _ => { };

    public SectionResultCacheTests(PluginFixture plugin)
    {
        _plugin = plugin;
        plugin.Save(new PluginConfiguration());
        _statistics = new PerUserComputedStatsCache(_userData.Proxy, NullLogger<PerUserComputedStatsCache>.Instance, _time, _server.Users.Proxy);
        _cache = NewCache();
        Listen(_cache);
    }

    public void Dispose() => _cache.Dispose();

    [Fact]
    public void An_answer_is_kept()
    {
        Assert.Equal(1, Read());
        Assert.Equal(1, Read());
    }

    [Fact]
    public void Answers_are_per_viewer_page_row_and_data()
    {
        Assert.Equal(1, Read());
        Assert.Equal(2, Read(data: "x"));
        Assert.Equal(3, Read("ContinueWatching"));
        using (PageContext.Enter("Films"))
        {
            Assert.Equal(4, Read());
        }

        Assert.Equal(1, Read());
    }

    [Theory]
    [InlineData("a library taken away")]
    [InlineData("a lower rating")]
    [InlineData("a lower sub-rating")]
    [InlineData("a blocked tag")]
    public void Less_access_shows_on_the_next_read_without_any_event(string change)
    {
        _server.Alice.SetPermission(PermissionKind.EnableAllFolders, true);
        Read();

        switch (change)
        {
            case "a library taken away": _server.Alice.SetPermission(PermissionKind.EnableAllFolders, false); break;
            case "a lower rating": _server.Alice.MaxParentalRatingScore = 6; break;
            case "a lower sub-rating": _server.Alice.MaxParentalRatingSubScore = 1; break;
            default: _server.Alice.SetPreference(PreferenceKind.BlockedTags, ["x"]); break;
        }

        Assert.Equal(2, Read());
        Assert.Equal(2, Read());
    }

    [Fact]
    public void Access_changed_while_a_row_is_built_leaves_nothing_to_serve()
    {
        _whileBuilding = n => { if (n == 1) { _server.Alice.MaxParentalRatingScore = 6; } };

        Read();

        Assert.Equal(2, Read());
    }

    [Fact]
    public void A_stop_saved_while_continue_watching_is_built_is_not_lost()
    {
        // The player says "stopped" and the client lands on home before Jellyfin has saved the position.
        _whileBuilding = n => { if (n == 1) { Watched(); } };

        Read("ContinueWatching");

        Assert.Equal(2, Read("ContinueWatching"));
        Assert.Equal(2, Read("ContinueWatching"));
    }

    [Fact]
    public void Settings_saved_while_a_row_is_built_are_not_lost()
    {
        _whileBuilding = n => { if (n == 1) { _plugin.Save(new PluginConfiguration { NumSectionsPerPage = 3 }); } };

        Read();

        Assert.Equal(2, Read());
    }

    [Fact]
    public void A_burst_that_settles_while_a_row_is_built_leaves_it_out_of_date()
    {
        _whileBuilding = n =>
        {
            if (n == 1)
            {
                _server.Libraries.Raise("ItemAdded", null, new ItemChangeEventArgs());
                _time.Advance(TimeSpan.FromMinutes(3));
                _cache.Settle();
            }
        };

        Read();

        Assert.Equal(1, Read()); // still theirs: served, and queued
        Assert.True(_cache.RebuildNext());
        Assert.Equal(2, Read());
    }

    [Fact]
    public async Task Someone_who_asks_after_a_change_does_not_get_the_build_that_began_before_it()
    {
        using ManualResetEventSlim started = new(), release = new();
        _whileBuilding = n =>
        {
            if (n == 1)
            {
                started.Set();
                Assert.True(release.Wait(Hang.Limit));
            }
        };
        Task<int> before = Task.Run(() => Read("ContinueWatching"));
        Assert.True(started.Wait(Hang.Limit));

        Watched();
        int after = await Task.Run(() => Read("ContinueWatching")).OrHang();
        release.Set();

        Assert.Equal(2, after);
        Assert.Equal(1, await before.OrHang());
        Assert.Equal(2, Read("ContinueWatching")); // the older build finished last and didn't replace the newer answer
    }

    [Fact]
    public void Readers_who_miss_together_share_one_build()
    {
        using ManualResetEventSlim release = new();
        _whileBuilding = _ => Assert.True(release.Wait(Hang.Limit));
        ConcurrentBag<int> answers = [];
        Thread[] readers = [.. Enumerable.Range(0, 4).Select(_ => new Thread(() => answers.Add(Read())))];
        foreach (Thread reader in readers)
        {
            reader.Start();
        }

        // Every reader is waiting: one inside the build, the rest for it (or, without sharing, inside builds of their own).
        Assert.True(SpinWait.SpinUntil(() => _built > 0 && readers.All(r => r.ThreadState.HasFlag(ThreadState.WaitSleepJoin)), Hang.Limit));
        release.Set();
        Assert.All(readers, r => Assert.True(r.Join(Hang.Limit)));

        Assert.Equal([1, 1, 1, 1], answers);
    }

    [Fact]
    public void A_build_that_fails_reaches_its_reader_and_the_next_one_tries_again()
    {
        _whileBuilding = n => { if (n == 1) { throw new InvalidOperationException("broken"); } };

        Assert.Throws<InvalidOperationException>(() => Read());

        Assert.Equal(2, Read());
    }

    [Fact]
    public void An_unregistered_row_is_empty_and_not_kept()
    {
        QueryResult<BaseItemDto> answer = _cache.Get("NoSuchRow", Payload(), null);

        Assert.Empty(answer.Items);
        Assert.Equal(0, _cache.RowsOf(_server.Alice.Id));
        Assert.Equal(0, _built);
    }

    [Fact]
    public void A_viewer_who_no_longer_exists_gets_nothing()
    {
        Assert.Empty(_cache.Get("Row", new HomeScreenSectionPayload { UserId = Guid.NewGuid() }, null).Items);
        Assert.Equal(0, _built);
    }

    [Fact]
    public void A_viewer_keeps_a_bounded_number_of_rows_the_least_read_going_first()
    {
        Read(data: "first");
        for (int i = 0; i < SectionResultCache.c_rowsPerViewer * 2; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            Read(data: $"{i}");
            _time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(1, Read(data: "first"));
        }

        Assert.Equal(SectionResultCache.c_rowsPerViewer, _cache.RowsOf(_server.Alice.Id));
    }

    [Fact]
    public void Parameters_no_row_reads_make_no_new_answer_and_are_not_kept()
    {
        Read(query: Query(("userId", "a"), ("api_key", "secret"), ("x", "1")));

        Assert.Equal(1, Read(query: Query(("x", "2"), ("Language", "de"))));
        RowRequest request = new("Row", Payload(), Query(("api_key", "secret"), ("enablerewatching", "true")));
        Assert.Equal(["EnableRewatching"], request.Query.Keys);
    }

    [Fact]
    public void Next_ups_cutoff_counts_by_the_day_and_its_rewatching_counts()
    {
        Assert.Equal(1, Read("NextUp", query: Query(("NextUpDateCutoff", "2026-01-02T03:04:05.000Z"), ("EnableRewatching", "false"))));
        Assert.Equal(1, Read("NextUp", query: Query(("nextUpDateCutoff", "2026-01-02T09:00:00.000Z"), ("EnableRewatching", "false"))));
        Assert.Equal(2, Read("NextUp", query: Query(("NextUpDateCutoff", "2026-01-03T03:04:05.000Z"), ("EnableRewatching", "false"))));
        Assert.Equal(3, Read("NextUp", query: Query(("NextUpDateCutoff", "2026-01-02T03:04:05.000Z"), ("EnableRewatching", "true"))));
        Assert.Equal(4, Read("NextUp", query: Query(("NextUpDateCutoff", "not a date"))));
    }

    [Fact]
    public void Every_parameter_a_section_reads_is_one_the_cache_passes_on()
    {
        string sections = Path.Combine(Path.GetDirectoryName(ThisFile())!, "../../src/Jellyfin.Plugin.HomeScreenSections/HomeScreen/Sections");
        string[] read = [.. Directory.EnumerateFiles(sections, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "queryCollection(?:\\.TryGetValue\\(|\\[)\"(\\w+)\"").Select(m => m.Groups[1].Value))
            .Where(name => name != "UserId") // handed on by one row to another, which doesn't read it
            .Distinct().Order()];

        Assert.Equal([RowRequest.EnableRewatching, RowRequest.NextUpDateCutoff], read);
    }

    [Fact]
    public void A_viewers_watching_rebuilds_their_other_rows_once_they_are_quiet()
    {
        Read();
        for (int episode = 0; episode < 12; episode++)
        {
            Watched();
            _time.Advance(TimeSpan.FromSeconds(1));
            _cache.Settle();
        }

        Assert.False(_cache.RebuildNext());
        _time.Advance(TimeSpan.FromSeconds(5));
        _cache.Settle();

        Assert.True(_cache.RebuildNext());
        Assert.False(_cache.RebuildNext());
        Assert.Equal(2, Read());
    }

    [Fact]
    public void Another_viewers_watching_and_a_position_saved_mid_play_change_nothing()
    {
        Read("ContinueWatching");
        Watched(Guid.NewGuid());
        Watched(reason: UserDataSaveReason.PlaybackProgress);

        Assert.Equal(1, Read("ContinueWatching"));
    }

    [Fact]
    public void Library_changes_rebuild_the_rows_in_use_and_only_those()
    {
        Read(data: "old");
        _time.Advance(TimeSpan.FromMinutes(61));
        Read(data: "recent");
        Read("Theme");
        LibraryChangedAndSettled();

        Assert.True(_cache.RebuildNext());
        Assert.False(_cache.RebuildNext());
        Assert.Equal(3 + 1, Read(data: "recent"));
    }

    [Theory]
    [InlineData("ItemAdded")]
    [InlineData("ItemUpdated")]
    [InlineData("ItemRemoved")]
    public void Every_kind_of_library_change_is_heard(string change)
    {
        Read();
        LibraryChangedAndSettled(change);

        Assert.True(_cache.RebuildNext());
    }

    [Fact]
    public void A_row_is_rebuilt_for_the_page_it_was_read_on()
    {
        List<string?> pages = [];
        _whileBuilding = _ => pages.Add(PageContext.Library);
        using (PageContext.Enter("Films"))
        {
            Read();
        }

        LibraryChangedAndSettled();
        Assert.True(_cache.RebuildNext());

        Assert.Equal(["Films", "Films"], pages);
    }

    [Fact]
    public void A_rebuild_is_not_a_read_so_a_row_nobody_reads_stops_being_rebuilt()
    {
        Read();
        _time.Advance(TimeSpan.FromMinutes(40));
        LibraryChangedAndSettled();
        Assert.True(_cache.RebuildNext());

        _time.Advance(TimeSpan.FromMinutes(40));
        LibraryChangedAndSettled();

        Assert.False(_cache.RebuildNext());
    }

    [Fact]
    public void An_out_of_date_row_is_served_within_the_hour_and_built_for_its_reader_after_it()
    {
        Read();
        LibraryChangedAndSettled();
        Assert.Equal(1, Read());

        _time.Advance(TimeSpan.FromMinutes(58));

        Assert.Equal(2, Read());
    }

    [Fact]
    public void A_row_nothing_changed_is_served_for_a_day_and_rebuilt_behind_when_old()
    {
        Read();
        _time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(1, Read());
        Assert.True(_cache.RebuildNext());
        Assert.Equal(2, Read());

        _time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(3, Read());
    }

    [Fact]
    public void Rows_nobody_can_be_served_any_more_are_dropped()
    {
        Read();
        _time.Advance(TimeSpan.FromHours(25));
        _cache.Settle();

        Assert.Equal(0, _cache.RowsOf(_server.Alice.Id));
    }

    [Fact]
    public void A_rebuild_that_fails_keeps_the_old_answer()
    {
        Read();
        LibraryChangedAndSettled();
        _whileBuilding = _ => throw new InvalidOperationException("broken");

        Assert.True(_cache.RebuildNext());

        Assert.Equal(1, Read());
    }

    [Fact]
    public void A_theme_shelf_follows_its_catalogue_and_the_day()
    {
        ConfigMapDirectory themes = new(_plugin.Scratch("themes"));
        themes.Write(("Films.json", "one"));
        _plugin.Save(new PluginConfiguration { ThemesDirectory = themes.Path });
        Read("Theme");
        Assert.Equal(1, Read("Theme"));

        themes.Write(("Films.json", "three"));
        Assert.Equal(2, Read("Theme"));

        _time.Advance(TimeSpan.FromHours(12));
        Assert.Equal(3, Read("Theme"));
    }

    [Fact]
    public void A_row_built_from_old_statistics_is_rebuilt_from_current_ones()
    {
        // Watch Again, as its section does it: the row shows how many titles the statistics counted when they ran.
        int watched = 0;
        int row = 0;
        _whileBuilding = _ => row = Statistics(() => watched);
        Read("WatchAgain");
        watched = 1;
        Watched();

        Read("WatchAgain");
        Assert.Equal(0, row); // nobody waits for the count
        Assert.True(_cache.RebuildNext());
        Assert.Equal(1, row);
        Assert.Equal(3, Read("WatchAgain"));
        Assert.False(_cache.RebuildNext());
    }

    [Fact]
    public void Something_watched_while_the_statistics_run_is_not_lost()
    {
        int watched = 0;
        int row = 0;
        _whileBuilding = _ => row = Statistics(() =>
        {
            int counted = watched;
            if (counted == 0)
            {
                watched = 1;
                Watched();
            }

            return counted;
        });
        Read("WatchAgain");

        Read("WatchAgain");
        Assert.True(_cache.RebuildNext());

        Assert.Equal(1, row);
    }

    [Fact]
    public void Statistics_from_before_an_access_change_are_not_used()
    {
        int row = 0;
        _whileBuilding = _ => row = Statistics(() => _server.Alice.MaxParentalRatingScore ?? 100);
        Read("WatchAgain");
        _server.Alice.MaxParentalRatingScore = 6;

        Read("WatchAgain");

        Assert.Equal(6, row);
    }

    [Fact]
    public void Statistics_read_while_a_page_lists_its_rows_follow_the_viewers_access()
    {
        // Outside a kept row: a page asks for the names of its genre, studio, decade and person rows.
        int Rating() => Statistics(() => _server.Alice.MaxParentalRatingScore ?? 100);
        Assert.Equal(100, Rating());

        _server.Alice.MaxParentalRatingScore = 6;

        Assert.Equal(6, Rating());
        Assert.Equal(6, Statistics(() => throw new InvalidOperationException("kept, so not computed again")));
    }

    [Fact]
    public void Statistics_that_fail_in_a_rebuild_leave_the_old_answer()
    {
        bool broken = false;
        _whileBuilding = _ => Statistics(() => broken ? throw new InvalidOperationException("broken") : 1);
        Read("Row");
        broken = true;
        Watched();
        _time.Advance(TimeSpan.FromSeconds(5));
        _cache.Settle();

        Assert.True(_cache.RebuildNext());

        Assert.Equal(1, Read("Row"));
    }

    [Fact]
    public async Task Outside_a_kept_row_old_statistics_are_served_and_refreshed_behind_as_upstream_does()
    {
        TaskCompletionSource refreshed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(1, Statistics(() => 1));
        Watched();

        Assert.Equal(1, Statistics(() =>
        {
            refreshed.TrySetResult();
            return 2;
        }));

        await refreshed.Task.OrHang();
    }

    [Fact]
    public void Statistics_refreshed_behind_a_reader_are_kept_under_the_access_they_were_asked_for_with()
    {
        // Whoever loads the viewer from the refresh's own thread finds a lower rating.
        int reader = Environment.CurrentManagedThreadId;
        User tightened = new("alice", "auth", "reset") { Id = _server.Alice.Id, MaxParentalRatingScore = 6 };
        _server.Users.On("GetUserById", _ => Environment.CurrentManagedThreadId == reader ? _server.Alice : tightened);
        Assert.Equal(1, Statistics(() => 1));
        Watched();
        Assert.Equal(1, Statistics(() => 2));

        // The old ones until the refresh is done, then the refreshed: this reader has nothing to compute.
        int read = 1;
        Assert.True(SpinWait.SpinUntil(() => (read = Statistics(() => throw new InvalidOperationException("not the reader's to compute"))) != 1, Hang.Limit));
        Assert.Equal(2, read);
    }

    [Fact]
    public void A_removed_accounts_rows_go()
    {
        Read();
        LibraryChangedAndSettled();
        _server.Users.On("GetUserById", _ => null);

        Assert.True(_cache.RebuildNext());

        Assert.Equal(0, _cache.RowsOf(_server.Alice.Id));
    }

    [Fact]
    public void Nothing_is_kept_while_no_event_would_reach_the_cache()
    {
        using SectionResultCache idle = NewCache();

        Read(cache: idle);

        Assert.Equal(2, Read(cache: idle));
    }

    [Fact]
    public async Task The_running_service_rebuilds_behind_and_lets_go_of_its_events()
    {
        int subscribedBefore = _userData.Subscribers("UserDataSaved");
        using SectionResultCache running = NewCache();
        await running.StartAsync(CancellationToken.None);
        Read(cache: running);
        TaskCompletionSource rebuilt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _whileBuilding = _ => rebuilt.TrySetResult();
        Watched();
        for (int look = 0; look < 100 && !rebuilt.Task.IsCompleted; look++)
        {
            // The service's timer may not exist yet: the clock moves on, slowly enough for the row to stay in use, until it does.
            _time.Advance(TimeSpan.FromSeconds(5));
            await rebuilt.Task.Briefly();
        }

        Assert.True(rebuilt.Task.IsCompleted);
        await running.StopAsync(CancellationToken.None).OrHang();

        Assert.Equal(subscribedBefore, _userData.Subscribers("UserDataSaved"));
        Assert.True(running.ExecuteTask!.IsCompletedSuccessfully);
    }

    private int Statistics(Func<int> compute)
        => _statistics.TryGetOrCompute(_server.Alice.Id, "watch-again-candidates", TimeSpan.FromHours(24), compute, out int value) ? value : -1;

    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static QueryCollection Query(params (string Name, string Value)[] values)
        => new(values.ToDictionary(v => v.Name, v => new StringValues(v.Value), StringComparer.OrdinalIgnoreCase));

    // Subscribes without the background loops: the tests take its steps themselves.
    private static void Listen(SectionResultCache cache)
    {
        using CancellationTokenSource stopped = new();
        stopped.Cancel();
        Task started = cache.StartAsync(stopped.Token);
        Assert.True(started.IsCompleted);
    }

    private HomeScreenSectionPayload Payload(string? data = null) => new() { UserId = _server.Alice.Id, AdditionalData = data };

    private void Watched(Guid? viewer = null, UserDataSaveReason reason = UserDataSaveReason.PlaybackFinished)
        => _userData.Raise("UserDataSaved", null, new UserDataSaveEventArgs { UserId = viewer ?? _server.Alice.Id, SaveReason = reason });

    private void LibraryChangedAndSettled(string change = "ItemAdded")
    {
        _server.Libraries.Raise(change, null, new ItemChangeEventArgs());
        _time.Advance(TimeSpan.FromMinutes(2));
        _cache.Settle();
    }

    // Reads a row; the answer says which build it came from.
    private int Read(string section = "Row", string? data = null, IQueryCollection? query = null, SectionResultCache? cache = null)
        => (cache ?? _cache).Get(section, Payload(data), query).TotalRecordCount;

    private SectionResultCache NewCache()
    {
        Fake<IHomeScreenManager> manager = Fake<IHomeScreenManager>.Create()
            .On("GetSection", args => s_registered.Contains((string)args[0]!) ? Fake<IHomeScreenSection>.Create().Proxy : null)
            .On("InvokeResultsDelegate", _ =>
            {
                int n = Interlocked.Increment(ref _built);
                _whileBuilding(n);
                return new QueryResult<BaseItemDto> { TotalRecordCount = n };
            });
        return new SectionResultCache(manager.Proxy, _server.Users.Proxy, _userData.Proxy, _server.Libraries.Proxy, _statistics, _time, NullLogger<SectionResultCache>.Instance);
    }
}
