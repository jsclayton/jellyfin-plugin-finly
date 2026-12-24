using System.Xml.Serialization;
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

        // Jellyfin makes its plugins folder at every start, and loads the plugin from it.
        Directory.CreateDirectory(Path.GetDirectoryName(_plugin.DataFolderPath)!);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void ASavedConfigurationWithARelayLoadsAndTheRelayIsIgnored()
    {
        // A file saved by an earlier build, which kept a relay the admin could change.
        const string Saved = """
            <?xml version="1.0" encoding="utf-8"?>
            <PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <Enabled>false</Enabled>
              <Relay>https://relay.example.com/apns</Relay>
            </PluginConfiguration>
            """;
        using var reader = new StringReader(Saved);

        var configuration = Assert.IsType<PluginConfiguration>(new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader));

        Assert.False(configuration.Enabled);
        var settings = new FinlySettings(() => configuration);
        Assert.Equal("https://getfinly.app/apns", settings.Relay);
        Assert.False(settings.Enabled);
    }

    [Fact]
    public void SettingsSaveOnlyTheSwitch()
    {
        _plugin.UpdateConfiguration(new PluginConfiguration { Enabled = false });

        var saved = new StringWriter();
        new XmlSerializer(typeof(PluginConfiguration)).Serialize(saved, Assert.IsType<PluginConfiguration>(_xml.Saved));
        Assert.DoesNotContain("Relay", saved.ToString(), StringComparison.Ordinal);
        Assert.False(_plugin.Configuration.Enabled);
    }

    [Fact]
    public void UninstallingDeletesTheSubscriptionsFile()
    {
        new SubscriptionStore(() => _plugin.DataFolderPath).Save(Array.Empty<Subscription>());
        Assert.True(File.Exists(Path.Combine(_plugin.DataFolderPath, SubscriptionStore.FileName)));

        _plugin.OnUninstalling();

        Assert.False(Directory.Exists(_plugin.DataFolderPath));
    }

    [Theory]
    [InlineData(Files.Later, true)]
    [InlineData(Files.Later, false)]
    [InlineData(Files.BadRow, true)]
    [InlineData(Files.BadRow, false)]
    public async Task UninstallingRemovesAFileThatCannotBeReadAndNothingBringsItBack(string content, bool readFirst)
    {
        using var server = new TestServer();
        var ann = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        server.Devices.SignIn(ann, "ann-phone", 1, "t1");
        server.AsSignIn("t1");
        File.WriteAllText(server.UnreadPath, Files.NotJson);
        File.WriteAllText(server.Store.FilePath + ".new", "{ half a fi");
        server.RestartWithFile(content);
        if (readFirst)
        {
            await server.Info();
        }

        server.Plugin.OnUninstalling();
        Assert.False(Directory.Exists(server.Folder));

        Assert.False((await server.Info()).Json.GetProperty("enabled").GetBoolean());
        Assert.Equal("disabled", (await server.Put(TestServer.Handle(), TestServer.Key(), 1)).Error);
        Assert.Equal(204, (await server.Delete()).Status);
        Assert.Empty(server.Subscriptions.Prune());
        Assert.Equal(200, server.Admin().Status);
        Assert.False(Directory.Exists(server.Folder));
    }

    [Fact]
    public async Task NothingIsRenamedAfterAnUninstallThatCouldNotDeleteTheFile()
    {
        // The plugin is uninstalled, but its file is there again, as when the delete failed.
        using var server = new TestServer();
        server.Plugin.OnUninstalling();
        Directory.CreateDirectory(server.Folder);
        server.RestartWithFile(Files.BadRow);
        var before = server.FolderContents();

        server.AsSignIn("t1");
        server.Devices.SignIn(Guid.NewGuid(), "phone", 1, "t1");
        await server.Info();
        await server.Put(TestServer.Handle(), TestServer.Key(), 1);
        await server.Delete();
        server.Subscriptions.Prune();

        Assert.Equal(before, server.FolderContents());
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

    [Theory]
    [InlineData(SubscriptionStore.FileName)]
    [InlineData(SubscriptionStore.FileName + ".new")]
    [InlineData(SubscriptionStore.UnreadFileName)]
    public void UninstallingDeletesTheOtherFilesWhenOneCannotBeDeleted(string stuck)
    {
        var folder = _plugin.DataFolderPath;
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { SubscriptionStore.FileName, SubscriptionStore.FileName + ".new", SubscriptionStore.UnreadFileName })
        {
            if (name == stuck)
            {
                // A folder where the file should be: deleting it as a file fails.
                Directory.CreateDirectory(Path.Combine(folder, name, "inside"));
            }
            else
            {
                File.WriteAllText(Path.Combine(folder, name), Files.BadRow);
            }
        }

        _plugin.OnUninstalling();

        Assert.Equal(new[] { stuck }, Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
        Assert.True(_plugin.IsRetired);
        Assert.Equal(LogLevel.Error, Assert.Single(_logger.Entries).Level);
    }

    [Fact]
    public void UninstallingLogsEachFileItCannotDelete()
    {
        var folder = _plugin.DataFolderPath;
        Directory.CreateDirectory(Path.Combine(folder, SubscriptionStore.FileName, "inside"));
        Directory.CreateDirectory(Path.Combine(folder, SubscriptionStore.UnreadFileName, "inside"));

        _plugin.OnUninstalling();

        Assert.Equal(2, _logger.Entries.Count);
        Assert.All(_logger.Entries, entry => Assert.Equal(LogLevel.Error, entry.Level));
        Assert.All(_logger.Entries, entry => Assert.True(entry.Exception is IOException or UnauthorizedAccessException));
    }

    [ClosedFolderFact]
    public void UninstallingSaysSoWhenItsFolderCannotBeReached()
    {
        // The plugins folder is closed: whether the data folder is there can't be told, so nothing counts as deleted.
        new SubscriptionStore(() => _plugin.DataFolderPath).Save(Array.Empty<Subscription>());
        using (new ClosedFolder(Path.GetDirectoryName(_plugin.DataFolderPath)!))
        {
            _plugin.OnUninstalling();
        }

        Assert.True(_plugin.IsRetired);
        Assert.NotEmpty(_logger.Entries);
        Assert.All(_logger.Entries, entry => Assert.Equal(LogLevel.Error, entry.Level));
        Assert.True(File.Exists(Path.Combine(_plugin.DataFolderPath, SubscriptionStore.FileName)));
    }

    [Fact]
    public void UninstallingWithNoDataFolderIsFine()
    {
        // Nobody ever registered: nothing to delete, and nothing to say.
        _plugin.OnUninstalling();

        Assert.False(Directory.Exists(_plugin.DataFolderPath));
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public void UninstallingWhileThePluginsFolderIsAwayLogsOneError()
    {
        // Its disk isn't mounted: the file can't be deleted, and it is there again when the disk is back.
        new SubscriptionStore(() => _plugin.DataFolderPath).Save(Array.Empty<Subscription>());
        using (new FolderAway(Path.GetDirectoryName(_plugin.DataFolderPath)!))
        {
            _plugin.OnUninstalling();
        }

        Assert.True(_plugin.IsRetired);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.IsType<DirectoryNotFoundException>(entry.Exception);
        Assert.Equal("Finly couldn't delete its subscriptions file while being uninstalled", entry.Message);
        Assert.True(File.Exists(Path.Combine(_plugin.DataFolderPath, SubscriptionStore.FileName)));
    }

    [Fact]
    public void DataFolderIsUnderThePluginsFolderAndNotVersioned()
    {
        Assert.Equal(Path.Combine(_root, "plugins", "Jellyfin.Plugin.Finly"), _plugin.DataFolderPath);
    }
}
