using Jellyfin.Plugin.Finly.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Finly;

/// <summary>
/// The Finly plugin. For now it only loads: it registers no services, routes or pages.
/// </summary>
/// <remarks>
/// Jellyfin creates only plugins built on <see cref="BasePlugin{TConfigurationType}"/>: a plain
/// <see cref="BasePlugin"/> fails in its plugin manager and is disabled.
/// </remarks>
public class Plugin : BasePlugin<PluginConfiguration>
{
    /// <summary>The plugin's ID. plugin.json names it too.</summary>
    public const string PluginId = "9473d908-67d5-4f8f-8ef1-b73268d3ffc0";

    /// <summary>The plugin's name, as the dashboard shows it.</summary>
    public const string PluginName = "Finly";

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin's paths.</param>
    /// <param name="xmlSerializer">Jellyfin's XML serializer, for the configuration file.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
    }

    /// <inheritdoc />
    public override string Name => PluginName;

    /// <inheritdoc />
    public override string Description => "Tells the Finly app about new episodes and seasons.";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(PluginId);
}
