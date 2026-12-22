using System.Xml;
using System.Xml.Serialization;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Library;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>
/// The plugin itself on a scratch directory, for code that reads HomeScreenSectionsPlugin.Instance. The instance is
/// static, so every test class that uses it is in this one collection and they run one after another.
/// </summary>
[CollectionDefinition(Name)]
public sealed class PluginInstance : ICollectionFixture<PluginFixture>
{
    public const string Name = "plugin instance";
}

public sealed class PluginFixture : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("hss-tests-");

    public PluginFixture()
    {
        Fake<IApplicationPaths> paths = Fake<IApplicationPaths>.Create()
            .On("get_PluginsPath", _ => Path.Combine(_directory.FullName, "plugins"))
            .On("get_PluginConfigurationsPath", _ => Path.Combine(_directory.FullName, "configurations"));
        Fake<IXmlSerializer> xml = Fake<IXmlSerializer>.Create()
            .On("DeserializeFromFile", args => ReadSettings((string)args[1]!))
            .On("SerializeToFile", args =>
            {
                using FileStream file = File.Create((string)args[1]!);
                new XmlSerializer(args[0]!.GetType()).Serialize(file, args[0]);
                return null;
            });
        Paths = paths.Proxy;
        Plugin = new HomeScreenSectionsPlugin(
            Paths,
            xml.Proxy,
            Fake<IServerConfigurationManager>.Create().Proxy,
            Fake<IServiceProvider>.Create().Proxy,
            Fake<IHomeScreenManager>.Create().On("RegisterBuiltInResultsDelegates", _ => null).Proxy,
            Fake<ITranslationManager>.Create().On("Initialize", _ => null).Proxy);
    }

    public HomeScreenSectionsPlugin Plugin { get; }

    public IApplicationPaths Paths { get; }

    /// <summary>A directory of this run's own.</summary>
    public string Scratch(string name) => Directory.CreateDirectory(Path.Combine(_directory.FullName, name, Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Saves settings as the dashboard does, which raises ConfigurationChanged.</summary>
    public void Save(PluginConfiguration settings) => Plugin.UpdateConfiguration(settings);

    public void Dispose() => _directory.Delete(recursive: true);

    public static PluginConfiguration ReadSettings(string path)
    {
        using XmlReader file = XmlReader.Create(path);
        return (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(file)!;
    }
}
