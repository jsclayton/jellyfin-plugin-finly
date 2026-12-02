using Jellyfin.Data.Queries;
using MediaBrowser.Controller.Devices;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Subscriptions;

/// <summary>
/// Every subscription on this server, and the rules that create, renew and end them (PROTOCOL.md § 11.2,
/// § 11.3 and § 12.2). Thread-safe: every call holds one lock, and every change is saved before it returns.
/// </summary>
public sealed class SubscriptionService
{
    /// <summary>The most subscriptions one user may hold (PROTOCOL.md § 14).</summary>
    public const int PerUser = 25;

    /// <summary>The most subscriptions one server may hold (PROTOCOL.md § 14).</summary>
    public const int PerServer = 10_000;

    private readonly SubscriptionStore _store;
    private readonly IDeviceManager _devices;
    private readonly TimeProvider _time;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly Lock _lock = new();
    private List<Subscription>? _subscriptions;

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

    private List<Subscription> Subscriptions
    {
        get
        {
            if (_subscriptions is null)
            {
                try
                {
                    _subscriptions = _store.Load().ToList();
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    // Start empty: each app registers again at its next daily info check. The next
                    // change replaces the file.
                    _logger.LogWarning("Finly couldn't read its subscriptions file, so it starts with none: {Reason}", e.Message);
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
    /// <returns>The subscription as stored, or <c>null</c> when the server holds <see cref="PerServer"/> already.</returns>
    public Subscription? Register(SignIn signIn, string handle, byte[] publicKey, int blobVersion)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var subscriptions = Subscriptions;
            subscriptions.RemoveAll(s => s.HasExpired(now));

            // One subscription per user and DeviceId. The same device row renews it; a newer row (a new
            // sign-in on the same phone) replaces it as a new one.
            var index = subscriptions.FindIndex(s => s.UserId.Equals(signIn.UserId) && string.Equals(s.DeviceId, signIn.DeviceId, StringComparison.Ordinal));
            if (index >= 0)
            {
                var old = subscriptions[index];
                var created = old.DeviceRowId == signIn.DeviceRowId ? old.Created : now;
                var updated = new Subscription(signIn.UserId, signIn.DeviceId, signIn.DeviceRowId, handle, publicKey, blobVersion, created, now);
                subscriptions[index] = updated;
                _store.Save(subscriptions);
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
                // Make room from sign-ins that have ended before refusing.
                PruneLocked(now);
                if (subscriptions.Count >= PerServer)
                {
                    return null;
                }
            }

            var added = new Subscription(signIn.UserId, signIn.DeviceId, signIn.DeviceRowId, handle, publicKey, blobVersion, now, now);
            subscriptions.Add(added);
            _store.Save(subscriptions);
            return added;
        }
    }

    /// <summary>Removes this sign-in's subscription, if it has one (PROTOCOL.md § 11.3).</summary>
    /// <param name="signIn">The sign-in.</param>
    public void Remove(SignIn signIn)
    {
        lock (_lock)
        {
            if (Subscriptions.RemoveAll(s => s.BelongsTo(signIn)) > 0)
            {
                _store.Save(Subscriptions);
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

    private void PruneLocked(DateTimeOffset now)
    {
        var subscriptions = Subscriptions;
        var removed = subscriptions.RemoveAll(s => s.HasExpired(now) || !SignInExists(s));
        if (removed > 0)
        {
            _store.Save(subscriptions);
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
