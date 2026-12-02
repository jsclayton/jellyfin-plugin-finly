namespace Jellyfin.Plugin.Finly.Configuration;

/// <summary>The plugin's settings as the routes read them, each time from the current configuration.</summary>
public sealed class FinlySettings
{
    private readonly Func<PluginConfiguration> _read;
    private readonly Func<bool> _isRetired;
    private readonly Action<PluginConfiguration> _save;

    /// <summary>Initializes a new instance of the <see cref="FinlySettings"/> class.</summary>
    /// <param name="read">Reads the current configuration.</param>
    /// <param name="isRetired">Whether the plugin has been uninstalled. None means it never is.</param>
    /// <param name="save">Saves new settings. None means they can't be changed.</param>
    public FinlySettings(Func<PluginConfiguration> read, Func<bool>? isRetired = null, Action<PluginConfiguration>? save = null)
    {
        _read = read;
        _isRetired = isRetired ?? (() => false);
        _save = save ?? (_ => throw new NotSupportedException("These settings can't be changed."));
    }

    /// <summary>Gets the relay in normal form, or <c>null</c> when the configured one isn't usable.</summary>
    public string? Relay => RelayAddress.Normalize(_read().Relay);

    /// <summary>Gets the relay as it is saved, whether or not it is usable.</summary>
    public string RelayAsSaved => _read().Relay;

    /// <summary>Gets a value indicating whether the admin's switch is on, whatever else stops sending.</summary>
    public bool SwitchOn => _read().Enabled;

    /// <summary>
    /// Gets a value indicating whether sending is on: the plugin is still installed, the admin's switch is on,
    /// and the relay is usable.
    /// </summary>
    public bool Enabled => !_isRetired() && _read().Enabled && Relay is not null;

    /// <summary>
    /// Saves the admin's switch and relay. Subscriptions are kept either way: turning the switch on again
    /// resumes sending to them.
    /// </summary>
    /// <param name="switchOn">Whether the plugin sends.</param>
    /// <param name="relay">The relay, which must be an <c>https</c> address.</param>
    /// <returns><c>false</c>, and nothing saved, when the relay isn't an <c>https</c> address.</returns>
    public bool Save(bool switchOn, string? relay)
    {
        var normal = RelayAddress.Normalize(relay);
        if (normal is null)
        {
            return false;
        }

        _save(new PluginConfiguration { Enabled = switchOn, Relay = normal });
        return true;
    }
}
