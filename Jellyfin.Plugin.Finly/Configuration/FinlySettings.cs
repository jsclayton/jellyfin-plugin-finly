namespace Jellyfin.Plugin.Finly.Configuration;

/// <summary>The plugin's settings as the routes read them, each time from the current configuration.</summary>
public sealed class FinlySettings
{
    private readonly Func<PluginConfiguration> _read;
    private readonly Func<bool> _isRetired;

    /// <summary>Initializes a new instance of the <see cref="FinlySettings"/> class.</summary>
    /// <param name="read">Reads the current configuration.</param>
    /// <param name="isRetired">Whether the plugin has been uninstalled. None means it never is.</param>
    public FinlySettings(Func<PluginConfiguration> read, Func<bool>? isRetired = null)
    {
        _read = read;
        _isRetired = isRetired ?? (() => false);
    }

    /// <summary>Gets the relay in normal form, or <c>null</c> when the configured one isn't usable.</summary>
    public string? Relay => RelayAddress.Normalize(_read().Relay);

    /// <summary>
    /// Gets a value indicating whether sending is on: the plugin is still installed, the admin's switch is on,
    /// and the relay is usable.
    /// </summary>
    public bool Enabled => !_isRetired() && _read().Enabled && Relay is not null;
}
