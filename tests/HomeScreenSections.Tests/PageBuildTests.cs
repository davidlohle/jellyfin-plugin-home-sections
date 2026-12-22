using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Data;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using Jellyfin.Plugin.HomeScreenSections.Services;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>A page is built once for everyone asking for it, and a failure reaches them instead of leaving them waiting.</summary>
[Collection(PluginInstance.Name)]
public sealed class PageBuildTests
{
    private readonly User _alice = new("alice", "auth", "reset") { Id = Guid.NewGuid() };
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly Row _first = new("First");
    private readonly Row _second = new("Second");
    private readonly UserSectionsDataCache _pages = new();
    private readonly PluginFixture _plugin;
    private readonly HomeScreenSectionService _service;
    private Exception? _brokenSettingsFile;
    private Action _whileListing = () => { };

    public PageBuildTests(PluginFixture plugin)
    {
        _plugin = plugin;
        Save();
        Fake<IHomeScreenManager> manager = Fake<IHomeScreenManager>.Create()
            .On("GetSectionTypes", _ => new IHomeScreenSection[] { _first, _second })
            .On("GetUserSettings", _ => _brokenSettingsFile != null ? throw _brokenSettingsFile
                : new ModularHomeUserSettings { EnabledSections = [.. _plugin.Plugin.Configuration.SectionSettings.Where(s => s.Enabled).Select(s => s.SectionId)] });
        _service = new HomeScreenSectionService(_time, Fake<IUserManager>.Create().On("GetUserById", args => (Guid)args[0]! == _alice.Id ? _alice : null).Proxy, manager.Proxy, NullLogger<HomeScreenSectionsPlugin>.Instance,
            Fake<ITranslationManager>.Create().On("Translate", args =>
            {
                _whileListing();
                return args[2];
            }).Proxy, _pages,
            Fake<IServerConfigurationManager>.Create().On("get_Configuration", _ => new ServerConfiguration()).Proxy);
    }

    [Fact]
    public async Task A_page_is_built_once_and_kept()
    {
        Assert.Equal(["First", "Second"], await Page());
        Assert.Equal(["First", "Second"], await Page());
        Assert.Equal(1, _first.Built);
    }

    [Fact]
    public async Task A_build_that_fails_fails_its_visit_and_the_next_one_builds_again()
    {
        _brokenSettingsFile = new FormatException("half a file");
        for (int visit = 0; visit < 3; visit++)
        {
            InvalidOperationException e = await Assert.ThrowsAsync<InvalidOperationException>(() => Page().OrHang());
            Assert.Same(_brokenSettingsFile, e.InnerException);
        }

        Assert.Empty(_pages.Cache);
        Assert.Empty(_pages.PageHashOwnerIds);
        _brokenSettingsFile = null;

        Assert.Equal(["First", "Second"], await Page());
    }

    [Fact]
    public async Task A_build_that_fails_fails_everyone_waiting_for_it()
    {
        using ManualResetEventSlim building = new(), release = new();
        _second.WhileBuilding = () =>
        {
            building.Set();
            Assert.True(release.Wait(Hang.Limit));
        };
        _second.OutsideTheGuard = () => throw new FormatException("broken");
        Task<string[]> builder = Task.Run(() => Page());
        Assert.True(building.Wait(Hang.Limit));
        Task<string[]> waiter = Page();
        Task<string[]> parts = Page(pageSize: 2, pageHash: Assert.Single(_pages.Cache.Keys));
        Assert.False(waiter.IsCompleted);

        release.Set();

        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.OrHang());
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiter.OrHang());
        await Assert.ThrowsAsync<InvalidOperationException>(() => parts.OrHang());
    }

    [Fact]
    public async Task A_visit_during_the_build_waits_for_the_whole_page_and_builds_nothing()
    {
        using ManualResetEventSlim building = new(), release = new();
        _second.WhileBuilding = () =>
        {
            building.Set();
            Assert.True(release.Wait(Hang.Limit));
        };
        Task<string[]> builder = Task.Run(() => Page());
        Assert.True(building.Wait(Hang.Limit));
        Task<string[]> waiter = Page();
        Assert.False(waiter.IsCompleted);

        release.Set();

        Assert.Equal(["First", "Second"], await builder.OrHang());
        Assert.Equal(["First", "Second"], await waiter.OrHang());
        Assert.Equal(1, _first.Built);
        Assert.Equal(1, _second.Built);
    }

    [Fact]
    public async Task A_page_asked_for_in_parts_gives_the_first_while_the_rest_is_built()
    {
        using ManualResetEventSlim release = new();
        _second.WhileBuilding = () => Assert.True(release.Wait(Hang.Limit));

        Assert.Equal(["First"], await Page(pageSize: 1, pageHash: Guid.NewGuid()).OrHang());

        release.Set();
        Assert.Equal(["Second"], await Page(page: 2, pageSize: 1, pageHash: Assert.Single(_pages.Cache.Keys)).OrHang());
    }

    [Fact]
    public async Task A_part_is_given_as_soon_as_its_rows_are_ready()
    {
        using ManualResetEventSlim first = new(), second = new();
        _first.WhileBuilding = () => Assert.True(first.Wait(Hang.Limit));
        _second.WhileBuilding = () => Assert.True(second.Wait(Hang.Limit));
        Task<string[]> part = Page(pageSize: 1, pageHash: Guid.NewGuid()); // it runs until it waits for the first row
        Assert.False(part.IsCompleted);

        first.Set();

        Assert.Equal(["First"], await part.OrHang());
        second.Set();
    }

    [Fact]
    public async Task A_page_forgotten_while_it_is_read_is_no_error()
    {
        await Page();
        Guid hash = Assert.Single(_pages.Cache.Keys);
        _pages.PageHashExpiry.TryRemove(hash, out _);

        Assert.Equal(2, _service.GetCachedSectionsForUser(_alice.Id, null, 1, 2, hash)!.Count);
        Assert.Empty(_pages.PageHashExpiry);
    }

    [Fact]
    public async Task A_row_that_finishes_while_the_rows_are_listed_is_not_taken_for_missing()
    {
        using ManualResetEventSlim release = new();
        _second.WhileBuilding = () => Assert.True(release.Wait(Hang.Limit));
        Assert.Equal(["First"], await Page(pageSize: 1, pageHash: Guid.NewGuid()).OrHang());
        (Guid hash, UserSectionsData page) = Assert.Single(_pages.Cache);

        _whileListing = () =>
        {
            // Listing found the first row alone; the second one finishes before it goes on.
            release.Set();
            Assert.True(SpinWait.SpinUntil(() => page.SectionsInProgress.IsEmpty, Hang.Limit));
        };

        Assert.Equal(["Second"], await Page(page: 2, pageSize: 1, pageHash: hash).OrHang());
    }

    [Fact]
    public async Task Nobody_waits_longer_than_the_limit_or_after_leaving()
    {
        using ManualResetEventSlim building = new(), release = new();
        _second.WhileBuilding = () =>
        {
            building.Set();
            Assert.True(release.Wait(Hang.Limit));
        };
        Task<string[]> builder = Task.Run(() => Page());
        Assert.True(building.Wait(Hang.Limit));
        using CancellationTokenSource gone = new();
        Task<string[]> waiter = Page();
        Task<string[]> leaver = Page(cancellationToken: gone.Token);

        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaver.OrHang());
        _time.Advance(PageBuild.LongestWait);
        await Assert.ThrowsAsync<TimeoutException>(() => waiter.OrHang());

        release.Set();
        Assert.Equal(["First", "Second"], await builder.OrHang());
    }

    [Theory]
    [InlineData(5, 1, 5)]
    [InlineData(3, 3, 3)]
    [InlineData(4, 5, 4)]
    public async Task A_rows_max_below_its_min_counts_as_the_min(int min, int max, int asked)
    {
        _first.Limit = 8;
        Save(min, max);

        await Page();

        Assert.Equal(asked, _first.Asked);
    }

    [Fact]
    public async Task A_saved_setting_shows_on_the_next_visit()
    {
        await Page();
        PluginConfiguration settings = new() { SectionSettings = [new SectionSettings { SectionId = "Second", Enabled = true, OrderIndex = 1, LowerLimit = 1, UpperLimit = 1 }] };
        _plugin.Save(settings);

        Assert.Equal(["Second"], await Page());
    }

    [Fact]
    public async Task A_change_to_what_the_viewer_may_see_builds_their_page_again()
    {
        await Page();
        _alice.SetPreference(PreferenceKind.EnabledFolders, ["one"]);

        await Page();
        await Page();

        Assert.Equal(2, _first.Built);
    }

    [Fact]
    public async Task Statistics_computed_for_a_viewer_whose_access_changed_since_are_not_kept_as_theirs()
    {
        PerUserComputedStatsCache statistics = new(Fake<IUserDataManager>.Create().Proxy, NullLogger<PerUserComputedStatsCache>.Instance, _time,
            Fake<IUserManager>.Create().On("GetUserById", _ => _alice).Proxy);
        int shown = 0;
        _alice.MaxParentalRatingScore = 100;
        _first.WhileBuilding = () =>
        {
            // As the genre and studio rows do: they load the viewer, then ask for statistics computed with that viewer.
            int? loaded = _alice.MaxParentalRatingScore;
            _alice.MaxParentalRatingScore = 6; // tightened between the two
            Assert.True(statistics.TryGetOrCompute(_alice.Id, "scores", TimeSpan.FromHours(24), () => loaded ?? 0, out shown));
        };

        await Page();
        Assert.Equal(100, shown);
        await Page();

        Assert.Equal(6, shown);
    }

    [Fact]
    public async Task A_page_with_themes_is_built_again_on_a_new_day_and_a_changed_catalogue_and_others_are_not()
    {
        string themes = _plugin.Scratch("themes");
        ConfigMapDirectory catalogues = new(themes);
        catalogues.Write(("Films.json", "one"));
        PluginConfiguration settings = _plugin.Plugin.Configuration;
        _time.SetUtcNow(new DateTimeOffset(_time.GetUtcNow().UtcDateTime.Date.AddDays(1).AddHours(23.75), TimeSpan.Zero));

        _plugin.Save(new PluginConfiguration { ThemesDirectory = catalogues.Path, SectionSettings = settings.SectionSettings });
        await Page();
        catalogues.Write(("Films.json", "another"));
        await Page();
        _time.Advance(TimeSpan.FromMinutes(30));
        await Page();
        Assert.Equal(1, _first.Built);

        _plugin.Save(new PluginConfiguration
        {
            ThemesDirectory = catalogues.Path,
            SectionSettings = [.. settings.SectionSettings, new SectionSettings { SectionId = "Theme", Enabled = true, OrderIndex = 3 }]
        });
        await Page();
        await Page();
        Assert.Equal(2, _first.Built);
        catalogues.Write(("Films.json", "a third"));
        await Page();
        Assert.Equal(3, _first.Built);
        for (int i = 0; i < 48; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(30)); // visits often enough to keep the page
            await Page();
        }

        Assert.Equal(4, _first.Built);
    }

    [Fact]
    public async Task A_page_nobody_asks_for_leaves_nothing_behind()
    {
        for (int visit = 0; visit < 3; visit++)
        {
            await Page();
            _time.Advance(TimeSpan.FromMinutes(62));
        }

        await Page();

        Assert.Equal(4, _first.Built);
        Guid page = Assert.Single(_pages.Cache.Keys);
        Assert.Equal([page], _pages.PageHashOwnerIds.Keys);
        Assert.Equal([page], _pages.PageHashExpiry.Keys);
        Assert.Equal([page], _pages.PageHashLibraries.Keys);
    }

    [Fact]
    public async Task A_page_with_no_rows_is_empty()
    {
        _plugin.Save(new PluginConfiguration());

        Assert.Empty(await Page().OrHang());
        Assert.Empty(await Page().OrHang());
    }

    [Fact]
    public async Task A_step_between_looking_and_waiting_is_not_missed()
    {
        PageBuild build = new();
        int looks = 0;

        await build.WaitUntil(
            () =>
            {
                if (++looks == 1)
                {
                    build.Step(); // the part becomes ready just after the look
                    return false;
                }

                return true;
            },
            _time,
            CancellationToken.None).OrHang();

        Assert.Equal(2, looks);
    }

    private void Save(int min = 1, int max = 1) => _plugin.Save(new PluginConfiguration
    {
        SectionSettings =
        [
            new SectionSettings { SectionId = "First", Enabled = true, OrderIndex = 1, LowerLimit = min, UpperLimit = max },
            new SectionSettings { SectionId = "Second", Enabled = true, OrderIndex = 2, LowerLimit = 1, UpperLimit = 1 }
        ]
    });

    private async Task<string[]> Page(int page = 1, int? pageSize = null, Guid? pageHash = null, CancellationToken cancellationToken = default)
        => [.. (await _service.MonitorLiveUpdatedSectionsForUser(_alice.Id, null, page, pageSize, pageHash, cancellationToken) ?? []).Select(r => r.Section!)];

    private sealed class Row(string name) : IHomeScreenSection
    {
        private int _built;
        private int _limitReads;

        public int Built => _built;

        public int Asked { get; private set; }

        public Action WhileBuilding { get; set; } = () => { };

        /// <summary>Runs where the builder's own catch around a section doesn't reach.</summary>
        public Action? OutsideTheGuard { get; set; }

        public string? Section { get; } = name;

        public string? DisplayText { get; set; } = name;

        public int? Limit
        {
            get
            {
                if (OutsideTheGuard != null && Interlocked.Increment(ref _limitReads) == 1)
                {
                    WhileBuilding();
                    OutsideTheGuard();
                }

                return field;
            }

            set;
        } = 1;

        public string? Route => null;

        public string? AdditionalData { get; set; }

        public object? OriginalPayload => null;

        public QueryResult<BaseItemDto> GetResults(HomeScreenSectionPayload payload, IQueryCollection queryCollection) => throw new NotSupportedException();

        public IEnumerable<IHomeScreenSection> CreateInstances(Guid? userId, int instanceCount)
        {
            Interlocked.Increment(ref _built);
            Asked = instanceCount;
            WhileBuilding();
            return [this];
        }

        public HomeScreenSectionInfo GetInfo() => new() { Section = Section, DisplayText = DisplayText, PluginConfigurationOptions = [] };
    }
}
