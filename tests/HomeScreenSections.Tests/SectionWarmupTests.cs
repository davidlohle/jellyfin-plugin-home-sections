using System.Collections.Concurrent;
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

[Collection(PluginInstance.Name)]
public sealed class SectionWarmupTests(PluginFixture plugin)
{
    [Fact]
    public async Task Home_and_the_pages_a_viewer_may_open_are_warmed_and_no_others()
    {
        SectionSettings[] rows = [new SectionSettings { SectionId = "Row", Enabled = true, OrderIndex = 1, LowerLimit = 1, UpperLimit = 1 }];
        plugin.Save(new PluginConfiguration
        {
            Enabled = true,
            SectionSettings = rows,
            LibraryPages = [new LibraryPage { Library = "Kids", SectionSettings = rows }, new LibraryPage { Library = "Films", SectionSettings = rows }]
        });
        FakeTimeProvider time = new(DateTimeOffset.UtcNow);
        Server server = new();
        server.AddLibrary("Kids", open: true);
        server.AddLibrary("Films", open: false);
        server.Alice.LastActivityDate = time.GetUtcNow().UtcDateTime;
        server.Users.On("GetUsers", _ => new[] { server.Alice });
        IUserDataManager userData = Fake<IUserDataManager>.Create().Proxy;
        ConcurrentQueue<string> warmed = [];
        Fake<IHomeScreenManager> manager = Fake<IHomeScreenManager>.Create()
            .On("GetSectionTypes", _ => new IHomeScreenSection[] { new Row() })
            .On("GetSection", _ => new Row())
            .On("GetUserSettings", _ => new ModularHomeUserSettings { EnabledSections = ["Row"] })
            .On("InvokeResultsDelegate", _ =>
            {
                warmed.Enqueue(PageContext.Library ?? "home");
                return new QueryResult<BaseItemDto>();
            });
        HomeScreenSectionService sections = new(time, server.Users.Proxy, manager.Proxy, NullLogger<HomeScreenSectionsPlugin>.Instance,
            Fake<ITranslationManager>.Create().On("Translate", args => args[2]).Proxy, new UserSectionsDataCache(),
            Fake<IServerConfigurationManager>.Create().On("get_Configuration", _ => new ServerConfiguration()).Proxy);
        using SectionResultCache cache = new(manager.Proxy, server.Users.Proxy, userData, server.Libraries.Proxy,
            new PerUserComputedStatsCache(userData, NullLogger<PerUserComputedStatsCache>.Instance, time, server.Users.Proxy), time, NullLogger<SectionResultCache>.Instance);
        using SectionWarmupService warmup = new(sections, cache, server.Users.Proxy, server.Libraries.Proxy, time, NullLogger<SectionWarmupService>.Instance);

        await warmup.StartAsync(CancellationToken.None);
        for (int look = 0; look < 100 && !warmup.ExecuteTask!.IsCompleted; look++)
        {
            time.Advance(TimeSpan.FromMinutes(1)); // its delay may not have begun yet
            await warmup.ExecuteTask.Briefly();
        }

        await warmup.ExecuteTask!.OrHang();
        Assert.Equal(["home", "Kids"], warmed);
    }

    private sealed class Row : IHomeScreenSection
    {
        public string? Section => "Row";

        public string? DisplayText { get; set; } = "Row";

        public int? Limit => 1;

        public string? Route => null;

        public string? AdditionalData { get; set; }

        public object? OriginalPayload => null;

        public QueryResult<BaseItemDto> GetResults(HomeScreenSectionPayload payload, IQueryCollection queryCollection) => throw new NotSupportedException();

        public IEnumerable<IHomeScreenSection> CreateInstances(Guid? userId, int instanceCount) => [this];

        public HomeScreenSectionInfo GetInfo() => new() { Section = Section, DisplayText = DisplayText, PluginConfigurationOptions = [] };
    }
}
