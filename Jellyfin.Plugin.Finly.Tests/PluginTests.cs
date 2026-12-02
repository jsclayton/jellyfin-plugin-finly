using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>The plugin's settings, and what uninstalling it removes.</summary>
public sealed class PluginTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
    private readonly RecordingXml _xml = new();
    private readonly Plugin _plugin;

    public PluginTests()
    {
        _plugin = new Plugin(new Paths(_root), _xml);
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

    private sealed class RecordingXml : IXmlSerializer
    {
        public object? Saved { get; private set; }

        public object DeserializeFromStream(Type type, Stream stream) => throw new NotSupportedException();

        public void SerializeToStream(object obj, Stream stream) => throw new NotSupportedException();

        public void SerializeToFile(object obj, string file) => Saved = obj;

        public object DeserializeFromFile(Type type, string file) => Activator.CreateInstance(type)!;

        public object DeserializeFromBytes(Type type, byte[] buffer) => throw new NotSupportedException();
    }

    private sealed class Paths : IApplicationPaths
    {
        public Paths(string root)
        {
            ProgramDataPath = root;
        }

        public string ProgramDataPath { get; }

        public string WebPath => Path.Combine(ProgramDataPath, "web");

        public string ProgramSystemPath => Path.Combine(ProgramDataPath, "system");

        public string DataPath => Path.Combine(ProgramDataPath, "data");

        public string ImageCachePath => Path.Combine(ProgramDataPath, "cache", "images");

        public string PluginsPath => Path.Combine(ProgramDataPath, "plugins");

        public string PluginConfigurationsPath => Path.Combine(PluginsPath, "configurations");

        public string LogDirectoryPath => Path.Combine(ProgramDataPath, "log");

        public string ConfigurationDirectoryPath => Path.Combine(ProgramDataPath, "config");

        public string SystemConfigurationFilePath => Path.Combine(ConfigurationDirectoryPath, "system.xml");

        public string CachePath => Path.Combine(ProgramDataPath, "cache");

        public string TempDirectory => Path.Combine(ProgramDataPath, "temp");

        public string VirtualDataPath => "%AppDataPath%";

        public string TrickplayPath => Path.Combine(DataPath, "trickplay");

        public string BackupPath => Path.Combine(DataPath, "backups");

        public void MakeSanityCheckOrThrow()
        {
        }

        public void CreateAndCheckMarker(string path, string markerName, bool recursive = false)
        {
        }
    }
}
