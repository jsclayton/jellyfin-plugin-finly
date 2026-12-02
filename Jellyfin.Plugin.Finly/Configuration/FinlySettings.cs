namespace Jellyfin.Plugin.Finly.Configuration;

/// <summary>The plugin's settings as the routes read them, each time from the current configuration.</summary>
public sealed class FinlySettings
{
    private readonly Func<PluginConfiguration> _read;

    /// <summary>Initializes a new instance of the <see cref="FinlySettings"/> class.</summary>
    /// <param name="read">Reads the current configuration.</param>
    public FinlySettings(Func<PluginConfiguration> read)
    {
        _read = read;
    }

    /// <summary>Gets the relay in normal form, or <c>null</c> when the configured one isn't usable.</summary>
    public string? Relay => RelayAddress.Normalize(_read().Relay);

    /// <summary>Gets a value indicating whether sending is on: the admin's switch, and a usable relay.</summary>
    public bool Enabled => _read().Enabled && Relay is not null;
}
