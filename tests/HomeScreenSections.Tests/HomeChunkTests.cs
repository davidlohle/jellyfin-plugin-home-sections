using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.HomeScreenSections.Helpers;
using Jellyfin.Plugin.HomeScreenSections.Model;
using Jellyfin.Plugin.HomeScreenSections.WebClient;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>The web client's home script is changed only when it has what the change needs.</summary>
public sealed class HomeChunkTests
{
    // The shape of the web client's home script: its module, between two others where the letters mean other things.
    private const string Chunk =
        "(self.w=self.w||[]).push([[1],{7:function(e,t,r){var p=r(1),T=r(2)},65126:function(e,t,r){r.d(t,{Ay:function(){return B}});"
        + "var n,i=r(46782);var s=r(5898),l=r(68309),u=r(53678);var p=r(24468);var I=r(40984);var T=r(70267);var b=r(22696);"
        + "function m(e){return p.Ay.getCardsHtml({items:e,shape:\"Book\"===t?(0,I.xK)(n):(0,I.UI)(n)})}"
        + "function k(f){return\"homevideos\"===f?(0,I.zP)(v):(0,I.UI)(v)}"
        + "function o(){return T.appRouter.getRouteUrl(n)+s.Ay.translate(\"X\")+(1)}"
        + "var B={getDefaultSection:N,loadSections:function(e,t,r,a){return i.A.tv},destroySections:D}},8:function(e,t,r){var B={a:1}}}]);";

    private readonly RecordingLogger<HomeChunk> _log = new();
    private readonly HomeChunk _homeChunk;

    public HomeChunkTests() => _homeChunk = new HomeChunk(_log);

    [Fact]
    public void A_script_with_every_name_gets_the_rows()
    {
        string changed = Change(Chunk, "12.4.0");

        Assert.NotEqual(Chunk, changed);
        Assert.Contains(",originalLoadSections:function(e,t,r,a){return i.A.tv}", changed, StringComparison.Ordinal);
        Assert.DoesNotContain("_hook}}", changed, StringComparison.Ordinal);
        Assert.Empty(_log.Entries);
    }

    [Theory]
    [InlineData("var p=r(24468)", "var q=r(24468)", "card builder")]
    [InlineData("p.Ay.getCardsHtml", "p.Az.getCardsHtml", "card builder")]
    [InlineData("i=r(46782)", "i=r(46783)", "layout manager")]
    [InlineData("i.A.tv", "i.B.tv", "layout manager")]
    [InlineData("T=r(70267)", "U=r(70267)", "router")]
    [InlineData("T.appRouter", "T.appRoute", "router")]
    [InlineData("(0,I.xK)", "(0,I.xL)", "card shapes")]
    [InlineData("(0,I.zP)", "(0,I.xK)", "card shapes")]
    [InlineData("s.Ay.translate", "s.A.translate", "translations")]
    [InlineData("b=r(22696)", "c=r(22696)", "imported modules")]
    [InlineData("65126:function(e,t,r)", "65126:function(e,t,n)", "exported object")]
    [InlineData("var B={getDefaultSection:N", "let B={getDefaultSection:N", "exported object")]
    [InlineData(",loadSections:", ",loadRows:", "exactly once")]
    [InlineData(",destroySections:D", ",loadSections:D", "exactly once")]
    public void A_script_without_one_of_them_is_served_as_it_came(string name, string renamed, string said)
    {
        string chunk = Chunk.Replace(name, renamed, StringComparison.Ordinal);
        Assert.NotEqual(Chunk, chunk);

        Assert.Equal(chunk, Change(chunk, "12.4.0"));
        Assert.Equal(chunk, Change(chunk, "12.4.0"));

        (LogLevel level, string message, _) = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.Contains(said, message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a script")]
    public void An_odd_script_is_served_as_it_came(string? chunk)
    {
        Assert.Equal(chunk ?? "", Change(chunk, "12.4.0"));
    }

    [Theory]
    [InlineData("13.0.0")]
    [InlineData(null)]
    public void A_version_nobody_gave_names_for_is_served_as_it_came(string? version)
    {
        // The change leaves its {{…_hook}} marks in then.
        Assert.Equal(Chunk, _homeChunk.Change(new PatchRequestPayload { Contents = Chunk }, version, _ => "var x={{cardbuilder_hook}}"));
        Assert.Contains("unfilled", Assert.Single(_log.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_change_that_throws_leaves_the_script_as_it_came()
    {
        FormatException broken = new("broken");

        Assert.Equal(Chunk, _homeChunk.Change(new PatchRequestPayload { Contents = Chunk }, "12.4.0", _ => throw broken));
        Assert.Same(broken, Assert.Single(_log.Entries).Exception);
    }

    [Fact]
    public void Every_minified_name_the_script_uses_is_checked()
    {
        using StreamReader reader = new(typeof(HomeScreenSectionsPlugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.HomeScreenSections.Controllers.loadSections.js")!);
        string script = reader.ReadToEnd();
        // x.Ay, x.A, x.default: a module's export.
        string[] used = [.. Regex.Matches(script, @"(?<![\w$.])([A-Za-z])\.(?:Ay?|default)\b").Select(m => m.Groups[1].Value).Distinct().Order()];

        Assert.Equal(["b", "l", "s", "u"], used);
        foreach (string name in used)
        {
            Assert.NotNull(HomeChunk.FindProblem(Regex.Replace(Chunk, $@"(?<![\w$.]){name}=r\(", "zz=r("), "12.4.0"));
        }
    }

    /// <summary>HSS_WEB_DIR: a built web client, Jellyfin's or our own.</summary>
    [FileFact("HSS_WEB_DIR")]
    public void A_built_web_client_has_every_name()
    {
        string[] chunks = [.. Directory.GetFiles(FileFactAttribute.Path("HSS_WEB_DIR"), "*.chunk.js").Select(File.ReadAllText).Where(c => c.Contains(",loadSections:", StringComparison.Ordinal))];

        string chunk = Assert.Single(chunks);
        Assert.Null(HomeChunk.FindProblem(chunk, "12.4.0"));
        Assert.NotEqual(chunk, Change(chunk, "12.4.0"));
    }

    // Upstream's own insertion, as the plugin makes it.
    private string Change(string? chunk, string version)
    {
        MethodInfo insert = typeof(TransformationPatches).GetMethod("InsertLoadSections", BindingFlags.NonPublic | BindingFlags.Static)!;
        return _homeChunk.Change(new PatchRequestPayload { Contents = chunk }, version, insert.CreateDelegate<Func<PatchRequestPayload, string>>());
    }

}
