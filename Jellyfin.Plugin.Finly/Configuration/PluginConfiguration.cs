using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Finly.Configuration;

/// <summary>
/// The plugin's settings, which Jellyfin keeps as XML.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>The relay Finly's app mints its handles from.</summary>
    public const string DefaultRelay = "https://getfinly.app/apns";

    /// <summary>
    /// Gets or sets a value indicating whether the plugin sends. When it is off, <c>info</c> says so
    /// and the plugin takes no new subscriptions and sends nothing, but keeps the subscriptions it has.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the relay the plugin posts to: an <c>https</c> address, kept in normal form
    /// (see <see cref="RelayAddress"/>).
    /// </summary>
    public string Relay { get; set; } = DefaultRelay;
}
