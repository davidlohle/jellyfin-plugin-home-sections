namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>
/// A directory as the kubelet mounts a ConfigMap (pkg/volume/util/atomic_writer.go): each file a link to "..data/name",
/// "..data" a link to a dated directory. An update writes a new directory and swaps "..data" by rename; the visible
/// links are left alone.
/// </summary>
internal sealed class ConfigMapDirectory(string path)
{
    private int _updates;

    public string Path { get; } = path;

    public void Write(params (string Name, string Text)[] files)
    {
        string data = $"..update_{++_updates}";
        Directory.CreateDirectory(System.IO.Path.Combine(Path, data));
        foreach ((string name, string text) in files)
        {
            File.WriteAllText(System.IO.Path.Combine(Path, data, name), text);
        }

        string swap = System.IO.Path.Combine(Path, "..data_tmp");
        Directory.CreateSymbolicLink(swap, data);
        string current = System.IO.Path.Combine(Path, "..data");
        if (Directory.Exists(current))
        {
            Directory.Delete(current); // .NET can't rename over a link to a directory in one step, as the kubelet does
        }

        Directory.Move(swap, current);
        foreach ((string name, _) in files)
        {
            string visible = System.IO.Path.Combine(Path, name);
            if (new FileInfo(visible).LinkTarget is null)
            {
                File.CreateSymbolicLink(visible, $"..data/{name}");
            }
        }
    }
}
