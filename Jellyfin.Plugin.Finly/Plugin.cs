using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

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
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>The plugin's ID. plugin.json names it too.</summary>
    public const string PluginId = "9473d908-67d5-4f8f-8ef1-b73268d3ffc0";

    /// <summary>The plugin's name, as the dashboard shows it.</summary>
    public const string PluginName = "Finly";

    private static Plugin? _instance;

    private readonly ILogger<Plugin> _logger;
    private volatile bool _isRetired;

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin's paths.</param>
    /// <param name="xmlSerializer">Jellyfin's XML serializer, for the configuration file.</param>
    /// <param name="logger">The logger.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger)
        : base(applicationPaths, xmlSerializer)
    {
        _logger = logger;
        _instance = this;
    }

    /// <summary>Gets the plugin Jellyfin created.</summary>
    /// <exception cref="InvalidOperationException">Jellyfin hasn't created it yet.</exception>
    public static Plugin Current => _instance ?? throw new InvalidOperationException("The Finly plugin hasn't been created yet.");

    /// <summary>
    /// Gets a value indicating whether the plugin has been uninstalled. Jellyfin keeps running it until the
    /// server restarts; from the moment it is uninstalled, it sends nothing and writes no subscription.
    /// </summary>
    public bool IsRetired => _isRetired;

    /// <inheritdoc />
    public override string Name => PluginName;

    /// <inheritdoc />
    public override string Description => "Tells the Finly app about new episodes and seasons.";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(PluginId);

    /// <summary>
    /// The plugin's page in the dashboard, and its script: <c>configurationpage?name=Finly</c> and
    /// <c>configurationpage?name=finly.js</c>.
    /// </summary>
    /// <returns>The pages, each an embedded resource.</returns>
    public IEnumerable<PluginPageInfo> GetPages() => new[]
    {
        new PluginPageInfo { Name = PluginName, EmbeddedResourcePath = typeof(Plugin).Namespace + ".Web.finly.html" },
        new PluginPageInfo { Name = "finly.js", EmbeddedResourcePath = typeof(Plugin).Namespace + ".Web.finly.js" },
    };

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

    /// <summary>
    /// Retires the plugin and deletes the subscriptions file: removing the plugin removes its data
    /// (PROTOCOL.md § 12.1). Never throws, so a file it can't delete doesn't stop the uninstall.
    /// </summary>
    /// <remarks>
    /// Jellyfin removes the plugin's install folder, but the plugin keeps running until the server restarts.
    /// Retiring it first means no route, sweep or send in that time writes the subscriptions back.
    /// </remarks>
    public override void OnUninstalling()
    {
        _isRetired = true;
        try
        {
            SubscriptionStore.DeleteIn(DataFolderPath);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Finly couldn't delete its subscriptions file while being uninstalled");
        }

        base.OnUninstalling();
    }
}
