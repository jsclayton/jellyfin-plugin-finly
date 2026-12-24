namespace Jellyfin.Plugin.Finly.Configuration;

/// <summary>The plugin's settings as the routes read them, each time from the current configuration.</summary>
public sealed class FinlySettings
{
    /// <summary>
    /// Finly's relay, the one the app mints its handles from. It is fixed: a handle opens only at the relay that
    /// sealed it (PROTOCOL.md § 5), so no other relay could send anything.
    /// </summary>
    public const string FinlyRelay = "https://getfinly.app/apns";

    private readonly Func<PluginConfiguration> _read;
    private readonly Func<bool> _isRetired;
    private readonly Action<PluginConfiguration> _save;
    private readonly Func<bool> _isLaterVersion;

    /// <summary>Initializes a new instance of the <see cref="FinlySettings"/> class, with Finly's relay.</summary>
    /// <param name="read">Reads the current configuration.</param>
    /// <param name="isRetired">Whether the plugin has been uninstalled. None means it never is.</param>
    /// <param name="save">Saves new settings. None means they can't be changed.</param>
    /// <param name="isLaterVersion">Whether a later version of the plugin wrote the subscriptions file. None means it never did.</param>
    public FinlySettings(Func<PluginConfiguration> read, Func<bool>? isRetired = null, Action<PluginConfiguration>? save = null, Func<bool>? isLaterVersion = null)
        : this(FinlyRelay, read, isRetired, save, isLaterVersion)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FinlySettings"/> class, with a stand-in relay for tests.</summary>
    /// <param name="relay">The relay: an <c>https</c> address, kept in normal form.</param>
    /// <param name="read">Reads the current configuration.</param>
    /// <param name="isRetired">Whether the plugin has been uninstalled. None means it never is.</param>
    /// <param name="save">Saves new settings. None means they can't be changed.</param>
    /// <param name="isLaterVersion">Whether a later version of the plugin wrote the subscriptions file. None means it never did.</param>
    /// <exception cref="ArgumentException">The relay isn't an <c>https</c> address.</exception>
    internal FinlySettings(string relay, Func<PluginConfiguration> read, Func<bool>? isRetired = null, Action<PluginConfiguration>? save = null, Func<bool>? isLaterVersion = null)
    {
        Relay = RelayAddress.Normalize(relay)
            ?? throw new ArgumentException("The relay must be an https address, with no query or fragment.", nameof(relay));
        _read = read;
        _isRetired = isRetired ?? (() => false);
        _save = save ?? (_ => throw new NotSupportedException("These settings can't be changed."));
        _isLaterVersion = isLaterVersion ?? (() => false);
    }

    /// <summary>Gets the relay the plugin posts to, in normal form (PROTOCOL.md § 11.1).</summary>
    public string Relay { get; }

    /// <summary>Gets a value indicating whether the admin's switch is on, whatever else stops sending.</summary>
    public bool SwitchOn => _read().Enabled;

    /// <summary>
    /// Gets a value indicating whether sending is on: the plugin is still installed, the admin's switch is on, and
    /// no later version of the plugin wrote the subscriptions file. Everything that asks whether to send asks here.
    /// </summary>
    /// <remarks>With the switch on, the first call reads the subscriptions file, and fails if it can't be read now.</remarks>
    public bool Enabled => !_isRetired() && SwitchOn && !_isLaterVersion();

    /// <summary>
    /// Saves the admin's switch. Subscriptions are kept either way: turning the switch on again resumes sending to them.
    /// </summary>
    /// <param name="switchOn">Whether the plugin sends.</param>
    public void Save(bool switchOn) => _save(new PluginConfiguration { Enabled = switchOn });
}
