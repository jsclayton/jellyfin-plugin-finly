using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Finly;

/// <summary>
/// The Finly plugin: its settings, and its data folder, where it keeps its subscriptions file.
/// </summary>
/// <remarks>
/// Jellyfin creates only plugins built on <see cref="BasePlugin{TConfigurationType}"/>: a plain
/// <see cref="BasePlugin"/> fails in its plugin manager and is disabled. Its data folder,
/// <c>&lt;plugins&gt;/Jellyfin.Plugin.Finly</c>, is not the versioned folder the plugin is installed in,
/// so the subscriptions survive an update.
/// </remarks>
public class Plugin : BasePlugin<PluginConfiguration>
{
    /// <summary>The plugin's ID. plugin.json names it too.</summary>
    public const string PluginId = "9473d908-67d5-4f8f-8ef1-b73268d3ffc0";

    /// <summary>The plugin's name, as the dashboard shows it.</summary>
    public const string PluginName = "Finly";

    private static Plugin? _instance;

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin's paths.</param>
    /// <param name="xmlSerializer">Jellyfin's XML serializer, for the configuration file.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        _instance = this;
    }

    /// <summary>Gets the plugin Jellyfin created.</summary>
    /// <exception cref="InvalidOperationException">Jellyfin hasn't created it yet.</exception>
    public static Plugin Current => _instance ?? throw new InvalidOperationException("The Finly plugin hasn't been created yet.");

    /// <inheritdoc />
    public override string Name => PluginName;

    /// <inheritdoc />
    public override string Description => "Tells the Finly app about new episodes and seasons.";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(PluginId);

    /// <summary>
    /// Saves new settings, with the relay in normal form. A relay that isn't <c>https</c> is refused
    /// (PROTOCOL.md § 11.1).
    /// </summary>
    /// <param name="configuration">The new settings.</param>
    /// <exception cref="ArgumentException">The relay isn't an <c>https</c> address.</exception>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        if (configuration is PluginConfiguration finly)
        {
            finly.Relay = RelayAddress.Normalize(finly.Relay)
                ?? throw new ArgumentException("The relay must be an https address, with no query or fragment.", nameof(configuration));
        }

        base.UpdateConfiguration(configuration);
    }

    /// <summary>Deletes the subscriptions file: removing the plugin removes its data (PROTOCOL.md § 12.1).</summary>
    public override void OnUninstalling()
    {
        SubscriptionStore.DeleteIn(DataFolderPath);
        base.OnUninstalling();
    }
}
