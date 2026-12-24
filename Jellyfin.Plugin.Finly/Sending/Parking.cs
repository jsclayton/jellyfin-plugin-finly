namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// The subscriptions the relay keeps asking to send again while it answers others (PROTOCOL.md § 12.5). A
/// <b>strike</b> is an <c>again</c> for a pair in a request where the relay gave another pair a real answer. A
/// subscription is parked when a strike comes a day or more after its first, with no real answer in between, and a
/// parked one is tried once a day. A real answer clears all of it.
/// </summary>
/// <remarks>
/// Kept in memory, so a restart forgets it, and kept for the handle: a registration that brings a new handle starts
/// clean. A time recorded later than now (the clock went back) is moved to now, and stays there, so a clock change
/// parks nobody early and holds a parked subscription for at most a day. Not thread-safe: the batcher calls it under
/// its own lock.
/// </remarks>
public sealed class Parking
{
    /// <summary>How long after its first strike a strike parks a subscription.</summary>
    public static readonly TimeSpan After = TimeSpan.FromHours(24);

    /// <summary>The least time between two tries of a parked subscription.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromHours(24);

    private readonly Dictionary<SignInKey, Entry> _entries = new();

    /// <summary>Whether the subscription is parked.</summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <returns>Whether it is parked.</returns>
    public bool IsParked(SignInKey key) => _entries.TryGetValue(key, out var entry) && entry.Parked;

    /// <summary>A strike for a subscription that isn't parked.</summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <param name="handle">Its handle.</param>
    /// <param name="now">When the answer arrived.</param>
    /// <returns>Whether this strike parks it. Its first try is then a day from now.</returns>
    public bool Strike(SignInKey key, string handle, DateTimeOffset now)
    {
        if (!_entries.TryGetValue(key, out var entry) || !string.Equals(entry.Handle, handle, StringComparison.Ordinal))
        {
            _entries[key] = new Entry(handle, now);
            return false;
        }

        entry.ClampToNow(now);
        if (entry.Parked || now - entry.FirstStrike < After)
        {
            return false;
        }

        entry.Parked = true;
        entry.LastTry = now;
        return true;
    }

    /// <summary>A parked subscription was tried, and got no real answer: its next try is a day from now.</summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <param name="now">When it was tried.</param>
    public void Tried(SignInKey key, DateTimeOffset now)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.Parked)
        {
            entry.LastTry = now;
        }
    }

    /// <summary>The relay gave the subscription a real answer: its strikes are cleared, and it is no longer parked.</summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <returns>Whether it was parked.</returns>
    public bool Clear(SignInKey key) => _entries.Remove(key, out var entry) && entry.Parked;

    /// <summary>
    /// When a parked subscription may next be tried: a day after its last try. <paramref name="now"/> or earlier
    /// when the subscription isn't parked, or may be tried now.
    /// </summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <param name="now">The time now.</param>
    /// <returns>Its next try.</returns>
    public DateTimeOffset NextTry(SignInKey key, DateTimeOffset now)
    {
        if (!_entries.TryGetValue(key, out var entry) || !entry.Parked)
        {
            return DateTimeOffset.MinValue;
        }

        entry.ClampToNow(now);
        return entry.LastTry + Gap;
    }

    /// <summary>
    /// Forgets every sign-in that isn't in <paramref name="keep"/>, and every one whose subscription now has
    /// another handle.
    /// </summary>
    /// <param name="keep">The sign-ins that still have a subscription, each with its handle.</param>
    /// <param name="now">The time now.</param>
    public void Forget(IReadOnlyDictionary<SignInKey, string> keep, DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries.ToList())
        {
            if (!keep.TryGetValue(key, out var handle) || !string.Equals(entry.Handle, handle, StringComparison.Ordinal))
            {
                _entries.Remove(key);
            }
            else
            {
                entry.ClampToNow(now);
            }
        }
    }

    private sealed class Entry
    {
        public Entry(string handle, DateTimeOffset firstStrike)
        {
            Handle = handle;
            FirstStrike = firstStrike;
        }

        public string Handle { get; }

        public DateTimeOffset FirstStrike { get; private set; }

        public bool Parked { get; set; }

        public DateTimeOffset LastTry { get; set; }

        /// <summary>
        /// Moves a time recorded after <paramref name="now"/> to <paramref name="now"/>. Kept where it was, the first
        /// strike would count as a day old a day late, and a parked subscription's next try would be as far off as
        /// the clock went back.
        /// </summary>
        public void ClampToNow(DateTimeOffset now)
        {
            if (FirstStrike > now)
            {
                FirstStrike = now;
            }

            if (LastTry > now)
            {
                LastTry = now;
            }
        }
    }
}
