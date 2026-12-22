using System.Text;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Library;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>Settings files written by earlier builds keep loading.</summary>
[Collection(PluginInstance.Name)]
public sealed class SettingsTests(PluginFixture plugin)
{
    private const string Saved = """
        <?xml version="1.0" encoding="utf-8"?>
        <PluginConfiguration>
          <Enabled>true</Enabled>
          <ThemesDirectory>/themes</ThemesDirectory>
          <SectionSettings>
            <SectionSettings>
              <SectionId>Theme</SectionId>
              <Enabled>true</Enabled>
              <LowerLimit>1</LowerLimit>
              <UpperLimit>1</UpperLimit>
              <OrderIndex>2</OrderIndex>
              <ViewMode>Auto</ViewMode>
              <PluginConfigurations>
                <Entry Key="seasonalFrom" Value="Films,Shows" Type="string" />
              </PluginConfigurations>
            </SectionSettings>
          </SectionSettings>
          <LibraryPages>
            <LibraryPage>
              <Library>Films</Library>
              <SectionSettings>
                <SectionSettings>
                  <SectionId>WatchAgain</SectionId>
                  <Enabled>true</Enabled>
                  <OrderIndex>4</OrderIndex>
                  <PoolPick>0</PoolPick>
                </SectionSettings>
              </SectionSettings>
            </LibraryPage>
          </LibraryPages>
        </PluginConfiguration>
        """;

    [Fact]
    public void A_saved_file_loads_with_its_pages_and_row_options()
    {
        string file = Path.Combine(plugin.Scratch("settings"), "saved.xml");
        File.WriteAllText(file, Saved, Encoding.UTF8);

        PluginConfiguration settings = PluginFixture.ReadSettings(file);

        SectionSettings theme = Assert.Single(settings.SectionSettings);
        Assert.Equal(SectionViewMode.Auto, theme.ViewMode);
        Assert.Equal("Films,Shows", theme.GetAdminConfig<string>("seasonalFrom"));
        Assert.Equal("WatchAgain", Assert.Single(Assert.Single(settings.LibraryPages).SectionSettings).SectionId);
        Assert.Equal("/themes", settings.ThemesDirectory);
    }

    /// <summary>HSS_SETTINGS_FILE: a settings file from a deployment, which stays out of this repository.</summary>
    [FileFact("HSS_SETTINGS_FILE")]
    public void The_deployed_settings_load()
    {
        PluginConfiguration settings = PluginFixture.ReadSettings(FileFactAttribute.Path("HSS_SETTINGS_FILE"));

        Assert.NotEmpty(settings.SectionSettings);
        Assert.All(settings.LibraryPages, page => Assert.NotEmpty(page.SectionSettings));
    }

    [Fact]
    public void A_library_page_reads_its_own_rows_and_home_reads_homes()
    {
        PluginConfiguration settings = new()
        {
            SectionSettings = [new SectionSettings { SectionId = "Home" }],
            LibraryPages = [new LibraryPage { Library = "Films", SectionSettings = [new SectionSettings { SectionId = "Page" }] }]
        };

        Assert.Equal("Home", Assert.Single(PageContext.Settings(settings)).SectionId);
        using (PageContext.Enter("films"))
        {
            Assert.Equal("Page", Assert.Single(PageContext.Settings(settings)).SectionId);
        }

        Assert.Null(PageContext.Library);
    }
}
