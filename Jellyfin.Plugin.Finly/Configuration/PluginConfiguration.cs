using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Finly.Configuration;

/// <summary>
/// The plugin's settings, which Jellyfin keeps as XML. The relay isn't one of them: it is fixed (see
/// <see cref="FinlySettings.FinlyRelay"/>). A file saved by an earlier build may still hold a <c>Relay</c> element;
/// Jellyfin's XML reader skips it.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether the plugin sends. When it is off, <c>info</c> says so
    /// and the plugin takes no new subscriptions and sends nothing, but keeps the subscriptions it has.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
