using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Sending;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyfin.Plugin.Finly;

/// <summary>Registers the plugin's services with Jellyfin.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Jellyfin creates the plugin after it registers services, so its folder and settings are read when
        // first used, not here.
        serviceCollection.AddSingleton(NewStore(() => Plugin.Current));
        serviceCollection.AddSingleton(services =>
            NewSettings(() => Plugin.Current, () => services.GetRequiredService<SubscriptionService>().IsLaterVersion));
        serviceCollection.TryAddSingleton(TimeProvider.System);
        serviceCollection.AddSingleton<SubscriptionService>();
        serviceCollection.AddHostedService<SubscriptionSweeper>();

        // One instance: the start-up check, and the routes, which offer only what it could seal.
        serviceCollection.AddSingleton<SealCheck>();
        serviceCollection.AddHostedService(services => services.GetRequiredService<SealCheck>());
        serviceCollection.AddSingleton<IBatchSender, RelaySender>();
        serviceCollection.AddSingleton<Batcher>();
        serviceCollection.AddHostedService<NewContentListener>();
    }

    /// <summary>The subscriptions file, in the plugin's data folder, written only while the plugin is installed.</summary>
    /// <param name="plugin">Finds the plugin, when the file is first used.</param>
    /// <returns>The store.</returns>
    internal static SubscriptionStore NewStore(Func<Plugin> plugin) =>
        new(() => plugin().DataFolderPath, () => plugin().IsRetired);

    /// <summary>
    /// The plugin's settings, saved as Jellyfin saves them. Sending is off once the plugin is uninstalled, and while
    /// the subscriptions file is a later version's.
    /// </summary>
    /// <param name="plugin">Finds the plugin, when the settings are first read.</param>
    /// <param name="isLaterVersion">Whether a later version of the plugin wrote the subscriptions file.</param>
    /// <param name="relay">A stand-in relay, for tests. None means Finly's relay.</param>
    /// <returns>The settings.</returns>
    internal static FinlySettings NewSettings(Func<Plugin> plugin, Func<bool> isLaterVersion, string relay = FinlySettings.FinlyRelay) =>
        new(relay, () => plugin().Configuration, () => plugin().IsRetired, c => plugin().UpdateConfiguration(c), isLaterVersion);
}
