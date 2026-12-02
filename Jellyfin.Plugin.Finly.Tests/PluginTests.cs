using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>The plugin's settings, and what uninstalling it removes.</summary>
public sealed class PluginTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
    private readonly RecordingXml _xml = new();
    private readonly RecordingLogger<Plugin> _logger = new();
    private readonly Plugin _plugin;

    public PluginTests()
    {
        _plugin = new Plugin(new TestPaths(_root), _xml, _logger);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void SettingsSaveTheRelayInNormalForm()
    {
        _plugin.UpdateConfiguration(new PluginConfiguration { Relay = "HTTPS://Relay.Example.com:443/apns/" });

        Assert.Equal("https://relay.example.com/apns", Assert.IsType<PluginConfiguration>(_xml.Saved).Relay);
        Assert.Equal("https://relay.example.com/apns", _plugin.Configuration.Relay);
    }

    [Theory]
    [InlineData("http://relay.example.com/apns")]
    [InlineData("")]
    [InlineData("https://relay.example.com/apns?key=1")]
    public void SettingsRefuseARelayThatIsNotHttps(string relay)
    {
        Assert.Throws<ArgumentException>(() => _plugin.UpdateConfiguration(new PluginConfiguration { Relay = relay }));
        Assert.Null(_xml.Saved);
    }

    [Fact]
    public void UninstallingDeletesTheSubscriptionsFile()
    {
        new SubscriptionStore(() => _plugin.DataFolderPath).Save(Array.Empty<Subscription>());
        Assert.True(File.Exists(Path.Combine(_plugin.DataFolderPath, SubscriptionStore.FileName)));

        _plugin.OnUninstalling();

        Assert.False(Directory.Exists(_plugin.DataFolderPath));
    }

    [Fact]
    public void UninstallingCarriesOnWhenTheFileCannotBeDeleted()
    {
        // A folder where the file should be: deleting it as a file fails.
        Directory.CreateDirectory(Path.Combine(_plugin.DataFolderPath, SubscriptionStore.FileName, "inside"));

        _plugin.OnUninstalling();

        Assert.True(_plugin.IsRetired);
        Assert.Equal(LogLevel.Error, Assert.Single(_logger.Entries).Level);
    }

    [Fact]
    public void UninstallingWithNoDataFolderIsFine()
    {
        _plugin.OnUninstalling();

        Assert.False(Directory.Exists(_plugin.DataFolderPath));
    }

    [Fact]
    public void DataFolderIsUnderThePluginsFolderAndNotVersioned()
    {
        Assert.Equal(Path.Combine(_root, "plugins", "Jellyfin.Plugin.Finly"), _plugin.DataFolderPath);
    }
}
