using Jellyfin.Plugin.Finly.Subscriptions;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// One sign-in, as the batcher keys its pending titles and its pushes: the user, the <c>DeviceId</c> and the
/// device row. A renewal keeps the key; a new sign-in on the same phone is a new one.
/// </summary>
/// <param name="UserId">The Jellyfin user.</param>
/// <param name="DeviceId">The sign-in's Jellyfin <c>DeviceId</c>.</param>
/// <param name="DeviceRowId">The sign-in's device row <c>Id</c>.</param>
public readonly record struct SignInKey(Guid UserId, string DeviceId, int DeviceRowId)
{
    /// <summary>The key of a subscription's sign-in.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <returns>Its key.</returns>
    public static SignInKey Of(Subscription subscription) =>
        new(subscription.UserId, subscription.DeviceId, subscription.DeviceRowId);
}

/// <summary>
/// The pushes-per-hour limit (PROTOCOL.md § 12.5): a subscription gets at most 2 pushes in any 60 minutes,
/// at least 20 minutes apart. Only a push the relay accepted counts. Kept in memory, so a restart forgets it.
/// Not thread-safe: the batcher calls it under its own lock.
/// </summary>
public sealed class Pacing
{
    /// <summary>The window the limit counts pushes in.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(60);

    /// <summary>The least time between two pushes to one subscription.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromMinutes(20);

    /// <summary>The most pushes to one subscription in any window.</summary>
    public const int PerWindow = 2;

    private readonly Dictionary<SignInKey, List<DateTimeOffset>> _pushes = new();

    /// <summary>Counts a push the relay accepted.</summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <param name="at">When it was accepted.</param>
    public void Count(SignInKey key, DateTimeOffset at)
    {
        if (!_pushes.TryGetValue(key, out var times))
        {
            _pushes[key] = times = new List<DateTimeOffset>();
        }

        times.Add(at);
        times.Sort();
    }

    /// <summary>
    /// When the subscription may next be sent a push: <paramref name="now"/> or earlier when it may be now.
    /// A push recorded later than <paramref name="now"/> (the clock went back) is moved to now, and stays there,
    /// so a clock change holds a subscription for at most an hour.
    /// </summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <param name="now">The time now.</param>
    /// <returns>Its next slot.</returns>
    public DateTimeOffset NextSlot(SignInKey key, DateTimeOffset now)
    {
        if (!_pushes.TryGetValue(key, out var times))
        {
            return now;
        }

        ClampToNow(times, now);
        var recent = times.Where(t => t > now - Window).ToList();
        var slot = now;
        if (recent.Count > 0)
        {
            slot = Later(slot, recent[^1] + Gap);
        }

        if (recent.Count >= PerWindow)
        {
            slot = Later(slot, recent[^PerWindow] + Window);
        }

        return slot;
    }

    /// <summary>Forgets pushes too old to matter, and every sign-in that isn't in <paramref name="keep"/>.</summary>
    /// <param name="keep">The sign-ins that still have a subscription.</param>
    /// <param name="now">The time now.</param>
    public void Forget(IReadOnlySet<SignInKey> keep, DateTimeOffset now)
    {
        foreach (var key in _pushes.Keys.ToList())
        {
            var times = _pushes[key];
            ClampToNow(times, now);
            times.RemoveAll(t => t <= now - Window);
            if (times.Count == 0 || !keep.Contains(key))
            {
                _pushes.Remove(key);
            }
        }
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>
    /// Moves every push recorded after <paramref name="now"/> to <paramref name="now"/>. Kept where it was, it would
    /// count as made now at every look, and the slot would slide forward until the clock caught up.
    /// </summary>
    private static void ClampToNow(List<DateTimeOffset> times, DateTimeOffset now)
    {
        for (var i = 0; i < times.Count; i++)
        {
            if (times[i] > now)
            {
                times[i] = now;
            }
        }
    }
}
