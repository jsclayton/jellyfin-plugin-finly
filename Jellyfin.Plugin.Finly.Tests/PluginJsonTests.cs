using System.Text.Json;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>plugin.json, which the release packages and the repository manifest read, agrees with the code.</summary>
public class PluginJsonTests
{
    [Fact]
    public void PluginJsonNamesThePluginTheCodeDeclares()
    {
        using var plugin = JsonDocument.Parse(File.ReadAllText(Path.Combine(FindRoot(), "plugin.json")));

        Assert.Equal(Plugin.PluginId, plugin.RootElement.GetProperty("guid").GetString());
        Assert.Equal(Plugin.PluginName, plugin.RootElement.GetProperty("name").GetString());
        Assert.Equal("10.11.9.0", plugin.RootElement.GetProperty("targetAbi").GetString());
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "plugin.json")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("plugin.json not found above " + AppContext.BaseDirectory);
    }
}
