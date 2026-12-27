using Jellyfin.Data.Queries;
using Jellyfin.Plugin.Finly.Sending;
using MediaBrowser.Controller.Devices;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>
/// Every subscription on this server, and the rules that create, renew and end them (PROTOCOL.md § 11.2,
/// § 11.3 and § 12.2). Thread-safe: every call holds one lock, and every change is saved before it returns.
/// A change that can't be saved fails its call and is forgotten: the next call reads the file again.
/// When a later version of the plugin wrote the file, it holds none and changes nothing until the server restarts.
/// </summary>
public sealed class SubscriptionService
{
    /// <summary>The most subscriptions one user may hold (PROTOCOL.md § 14).</summary>
    public const int PerUser = 25;

    /// <summary>The most subscriptions one server may hold (PROTOCOL.md § 14).</summary>
    public const int PerServer = 10_000;

    /// <summary>
    /// How long a full server waits between checks of every sign-in when it refuses a register. The check
    /// asks Jellyfin about each subscription's device row, under the lock, so it is costly at this size.
    /// </summary>
    public static readonly TimeSpan FullServerPruneInterval = TimeSpan.FromHours(1);

    private readonly SubscriptionStore _store;
    private readonly IDeviceManager _devices;
    private readonly TimeProvider _time;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly Lock _lock = new();
    private List<Subscription>? _subscriptions;
    private bool _isLaterVersion;
    private DateTimeOffset? _lastPrune;

    /// <summary>Initializes a new instance of the <see cref="SubscriptionService"/> class.</summary>
    /// <param name="store">The subscriptions file.</param>
    /// <param name="devices">Jellyfin's device rows: the sign-ins.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger. Nothing about a subscription is logged but counts.</param>
    public SubscriptionService(SubscriptionStore store, IDeviceManager devices, TimeProvider time, ILogger<SubscriptionService> logger)
    {
        _store = store;
        _devices = devices;
        _time = time;
        _logger = logger;
    }

    /// <summary>Gets how many subscriptions the server holds.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return Subscriptions.Count;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether a later version of the plugin wrote the subscriptions file. The file is then
    /// never touched, and nothing is sent, until the server restarts. Reads the file if nothing has yet.
    /// </summary>
    public bool IsLaterVersion
    {
        get
        {
            lock (_lock)
            {
                _ = Subscriptions;
                return _isLaterVersion;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether a subscriptions file the plugin couldn't read is kept beside its own now.
    /// Reads the file first if nothing has yet, so one that can't be read is already moved aside.
    /// </summary>
    public bool HasUnreadFile
    {
        get
        {
            lock (_lock)
            {
                _ = Subscriptions;
                return _store.HasUnreadFile;
            }
        }
    }

    private List<Subscription> Subscriptions
    {
        get
        {
            if (_store.IsRetired)
            {
                // The plugin was uninstalled: forget every subscription. The store writes nothing from now on.
                _isLaterVersion = false;
                _subscriptions?.Clear();
                return _subscriptions ??= new List<Subscription>();
            }

            if (_subscriptions is null)
            {
                try
                {
                    _subscriptions = _store.Load().ToList();
                }
                catch (UnreadableFileException e) when (e.Kind == UnreadableKind.LaterVersion)
                {
                    // Not damaged, only newer: the version that wrote it can still read it, so leave it as it is.
                    _logger.LogWarning("A later version of the Finly plugin wrote the subscriptions file, so it is left as it is, and sending is off until the plugin is updated");
                    _isLaterVersion = true;
                    _subscriptions = new List<Subscription>();
                }
                catch (UnreadableFileException e)
                {
                    // Move the file out of the way before anything can be written, and start with none: each app
                    // registers again at its next daily info check. An I/O error, here or on reading, isn't caught:
                    // the list stays unread, nothing is written, and the next call tries again.
                    _store.MoveAside();
                    _logger.LogWarning("Finly couldn't read its subscriptions file, so it keeps it as {Name} and starts with none: {Kind}", SubscriptionStore.UnreadFileName, e.Kind);
                    _subscriptions = new List<Subscription>();
                }
            }

            return _subscriptions;
        }
    }

    /// <summary>
    /// Finds this sign-in's subscription. A stored subscription from an earlier device row with the same
    /// <c>DeviceId</c>, or one past its 60 days, is not this sign-in's.
    /// </summary>
    /// <param name="signIn">The sign-in.</param>
    /// <returns>The subscription, or <c>null</c>.</returns>
    public Subscription? Find(SignIn signIn)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            return Subscriptions.Find(s => s.BelongsTo(signIn) && !s.HasExpired(now));
        }
    }

    /// <summary>
    /// Creates or renews this sign-in's subscription (PROTOCOL.md § 11.2).
    /// </summary>
    /// <param name="signIn">The sign-in.</param>
    /// <param name="handle">The handle, already checked.</param>
    /// <param name="publicKey">The public key, already checked.</param>
    /// <param name="blobVersion">The blob version chosen.</param>
    /// <returns>
    /// The subscription as stored, or <c>null</c> when the server holds <see cref="PerServer"/> already, the
    /// plugin has been uninstalled, or a later version of it wrote the file.
    /// </returns>
    public Subscription? Register(SignIn signIn, string handle, byte[] publicKey, int blobVersion)
    {
        lock (_lock)
        {
            if (_store.IsRetired)
            {
                return null;
            }

            var now = _time.GetUtcNow();
            var subscriptions = Subscriptions;
            if (_isLaterVersion)
            {
                return null;
            }

            subscriptions.RemoveAll(s => s.HasExpired(now));

            // One subscription per user and DeviceId. The same device row renews it; a newer row (a new
            // sign-in on the same phone) replaces it as a new one.
            var index = subscriptions.FindIndex(s => s.UserId.Equals(signIn.UserId) && string.Equals(s.DeviceId, signIn.DeviceId, StringComparison.Ordinal));
            if (index >= 0)
            {
                var old = subscriptions[index];
                var renews = old.DeviceRowId == signIn.DeviceRowId;
                var updated = new Subscription(
                    signIn.UserId,
                    signIn.DeviceId,
                    signIn.DeviceRowId,
                    handle,
                    publicKey,
                    blobVersion,
                    renews ? old.Created : now,
                    now,
                    SenderKeyFor(blobVersion, renews ? old.SenderKey : null));
                subscriptions[index] = updated;
                Save(subscriptions);
                return updated;
            }

            var mine = subscriptions.Where(s => s.UserId.Equals(signIn.UserId)).ToList();
            if (mine.Count >= PerUser)
            {
                // The user's 26th sign-in: the one renewed longest ago goes (PROTOCOL.md § 12.2).
                var oldest = mine.OrderBy(s => s.Renewed).ThenBy(s => s.Created).First();
                subscriptions.Remove(oldest);
            }
            else if (subscriptions.Count >= PerServer)
            {
                // Make room from sign-ins that have ended before refusing, at most once an hour. Expired
                // subscriptions are gone already, and the daily sweep still checks every sign-in.
                if (_lastPrune is not { } last || (now - last).Duration() >= FullServerPruneInterval)
                {
                    PruneLocked(now);
                }

                if (subscriptions.Count >= PerServer)
                {
                    return null;
                }
            }

            var added = new Subscription(signIn.UserId, signIn.DeviceId, signIn.DeviceRowId, handle, publicKey, blobVersion, now, now, SenderKeyFor(blobVersion, null));
            subscriptions.Add(added);
            Save(subscriptions);
            return added;
        }
    }

    /// <summary>Removes this sign-in's subscription, if it has one (PROTOCOL.md § 11.3).</summary>
    /// <param name="signIn">The sign-in.</param>
    /// <returns>
    /// <c>true</c> when it has none now. <c>false</c> when a later version of the plugin wrote the file, which may
    /// still hold one.
    /// </returns>
    public bool Remove(SignIn signIn)
    {
        lock (_lock)
        {
            if (Subscriptions.RemoveAll(s => s.BelongsTo(signIn)) > 0)
            {
                Save(Subscriptions);
            }

            return !_isLaterVersion;
        }
    }

    /// <summary>
    /// Deletes this subscription, as it was handed out, when the relay answers <c>gone</c> (PROTOCOL.md § 12.2, 3).
    /// If its sign-in has renewed since, the renewed one has a new handle and is kept.
    /// </summary>
    /// <param name="subscription">The subscription, as <see cref="Prune"/> returned it.</param>
    public void Delete(Subscription subscription)
    {
        lock (_lock)
        {
            if (Subscriptions.RemoveAll(s => ReferenceEquals(s, subscription)) > 0)
            {
                Save(Subscriptions);
            }
        }
    }

    /// <summary>
    /// Ends every subscription whose sign-in is gone from the server, or that is past its 60 days
    /// (PROTOCOL.md § 12.2, 2 and 4). Runs before every send, and once a day.
    /// </summary>
    /// <returns>The subscriptions that remain.</returns>
    public IReadOnlyList<Subscription> Prune()
    {
        lock (_lock)
        {
            PruneLocked(_time.GetUtcNow());
            return Subscriptions.ToList();
        }
    }

    /// <summary>
    /// The sender's key for a register: none for version 1. For version 2, the one a renewal keeps, so an app whose
    /// answer was lost gets the same one when it asks again, or else a new one.
    /// </summary>
    private static SenderKey? SenderKeyFor(int blobVersion, SenderKey? kept) =>
        blobVersion == Blob.Version2 ? kept ?? SenderKey.New() : null;

    /// <summary>
    /// Saves the list. If the save fails, the list in memory, which holds a change the file doesn't, is dropped, so
    /// the plugin never answers from a list its file doesn't hold. The next call reads the file again.
    /// </summary>
    private void Save(List<Subscription> subscriptions)
    {
        try
        {
            _store.Save(subscriptions);
        }
        catch
        {
            _subscriptions = null;
            throw;
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        var subscriptions = Subscriptions;
        _lastPrune = now;
        var removed = subscriptions.RemoveAll(s => s.HasExpired(now) || !SignInExists(s));
        if (removed > 0)
        {
            Save(subscriptions);
            _logger.LogInformation("Finly ended {Count} subscriptions whose sign-in is gone or that weren't renewed", removed);
        }
    }

    /// <summary>
    /// Whether the subscription's sign-in still exists: a device row for its user and <c>DeviceId</c>
    /// whose <c>Id</c> is the one that registered (PROTOCOL.md § 12.2, 2).
    /// </summary>
    private bool SignInExists(Subscription subscription) =>
        _devices.GetDevices(new DeviceQuery { UserId = subscription.UserId, DeviceId = subscription.DeviceId })
            .Items
            .Any(row => row.Id == subscription.DeviceRowId
                && row.UserId.Equals(subscription.UserId)
                && string.Equals(row.DeviceId, subscription.DeviceId, StringComparison.Ordinal));
}
