using Jellyfin.Plugin.HomeScreenSections.Helpers;
using Jellyfin.Plugin.HomeScreenSections.Model;
using Jellyfin.Plugin.HomeScreenSections.Services;
using Jellyfin.Plugin.HomeScreenSections.WebClient;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>The web client's home script, from start-up to the page: a client the rows can't go into is said to be one.</summary>
[Collection(PluginInstance.Name)]
public sealed class StartupServiceTests(PluginFixture plugin)
{
    [Theory]
    [InlineData("var B={a:1,loadSections:f}", 0)]
    [InlineData("var B={a:1,loadRows:f}", 1)]
    public async Task A_web_client_without_the_home_script_is_an_error_once(string script, int errors)
    {
        string web = plugin.Scratch("web");
        await File.WriteAllTextAsync(Path.Combine(web, "1.abc.chunk.js"), script);
        await File.WriteAllTextAsync(Path.Combine(web, "2.abc.chunk.js"), "var C=1");
        RecordingLogger<HomeScreenSectionsPlugin> log = new();
        StartupService startup = new(
            Fake<IServerApplicationHost>.Create().Proxy,
            Fake<IApplicationPaths>.Create().On("get_WebPath", _ => web).On("get_PluginConfigurationsPath", _ => plugin.Scratch("configurations")).Proxy,
            Fake<ILibraryManager>.Create().On("GetVirtualFolders", _ => new List<VirtualFolderInfo>()).Proxy,
            Fake<IServerConfigurationManager>.Create().On("GetConfiguration", _ => new NetworkConfiguration()).Proxy,
            log);

        await startup.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(errors, log.Entries.Count(e => e.Level == LogLevel.Error && e.Message.Contains(web, StringComparison.Ordinal)));
    }

    [Fact]
    public void The_script_the_web_client_is_given_goes_through_the_guard()
    {
        RecordingLogger<HomeChunk> log = new();
        HomeChunk guard = new(log);
        plugin.Plugin.ServiceProvider = Fake<IServiceProvider>.Create().On("GetService", args => (Type)args[0]! == typeof(HomeChunk) ? guard : null).Proxy;
        const string Script = "[[1],{1:function(e,t,r){var B={a:1,loadSections:f}}}]"; // the place, without any of the names

        Assert.Equal(Script, TransformationPatches.LoadSections(new PatchRequestPayload { Contents = Script }));
        Assert.Equal(LogLevel.Error, Assert.Single(log.Entries).Level);
    }
}
