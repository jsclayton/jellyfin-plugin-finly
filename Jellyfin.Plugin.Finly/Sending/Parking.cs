namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// The subscriptions the relay keeps asking to send again while it answers others (PROTOCOL.md § 12.5). A
/// <b>strike</b> is an <c>again</c> from the relay for a subscription when the relay has given another subscription
/// a real answer in the same request, or at any time since this subscription was last sent. A subscription is
/// parked when a strike comes a day or more after its first, with no real answer of its own in between, and a
/// parked one is tried once a day. A real answer of its own clears all of it.
/// </summary>
/// <remarks>
/// <para>
/// "Since it was last sent" is counted, not timed: the relay's real answers are counted, and a subscription
/// remembers the count at each send. So no clock change makes a strike or hides one.
/// </para>
/// <para>
/// Kept in memory, so a restart forgets it, and kept for the handle: a registration that brings a new handle starts
/// clean. A time recorded later than now (the clock went back) is moved to now, and stays there, so a clock change
/// parks nobody early and holds a parked subscription for at most a day. Not thread-safe: the batcher calls it under
/// its own lock.
/// </para>
/// </remarks>
public sealed class Parking
{
    /// <summary>How long after its first strike a strike parks a subscription.</summary>
    public static readonly TimeSpan After = TimeSpan.FromHours(24);

    /// <summary>The least time between two tries of a parked subscription.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromHours(24);

    private readonly Dictionary<SignInKey, Entry> _entries = new();

    // How many real answers the relay has given, to anyone.
    private long _answers;

    /// <summary>Whether the subscription is parked.</summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <returns>Whether it is parked.</returns>
    public bool IsParked(SignInKey key) => _entries.TryGetValue(key, out var entry) && entry.Parked;

    /// <summary>
    /// The subscription is about to be sent. An <c>again</c> for this send is a strike if the relay has given anyone
    /// else a real answer since the send before it, or gives one from now on. A first send has no send before it,
    /// so only what the relay answers from now on counts.
    /// </summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <param name="handle">Its handle.</param>
    public void Sent(SignInKey key, string handle)
    {
        if (!_entries.TryGetValue(key, out var entry) || !string.Equals(entry.Handle, handle, StringComparison.Ordinal))
        {
            _entries[key] = new Entry(handle, _answers);
            return;
        }

        entry.AnswersBefore = entry.AnswersAtSend;
        entry.AnswersAtSend = _answers;
    }

    /// <summary>
    /// The relay gave the subscription a real answer. It counts for every other subscription's strikes. Its own
    /// strikes are cleared, and it is no longer parked.
    /// </summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <returns>Whether it was parked.</returns>
    public bool Answered(SignInKey key)
    {
        _answers++;
        return _entries.Remove(key, out var entry) && entry.Parked;
    }

    /// <summary>The relay asked for the push of a subscription that isn't parked again.</summary>
    /// <param name="key">The subscription's sign-in.</param>
    /// <param name="handle">Its handle.</param>
    /// <param name="now">When the answer arrived.</param>
    /// <returns>Whether this is a strike that parks it. Its first try is then a day from now.</returns>
    public bool Again(SignInKey key, string handle, DateTimeOffset now)
    {
        // No strike unless the relay has answered someone else meanwhile: the trouble may be the relay's.
        if (!_entries.TryGetValue(key, out var entry)
            || !string.Equals(entry.Handle, handle, StringComparison.Ordinal)
            || _answers == entry.AnswersBefore)
        {
            return false;
        }

        entry.ClampToNow(now);
        if (entry.FirstStrike is not { } first)
        {
            entry.FirstStrike = now;
            return false;
        }

        if (entry.Parked || now - first < After)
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
        public Entry(string handle, long answers)
        {
            Handle = handle;
            AnswersBefore = answers;
            AnswersAtSend = answers;
        }

        public string Handle { get; }

        /// <summary>Gets or sets the count of the relay's real answers at the send before the last one.</summary>
        public long AnswersBefore { get; set; }

        /// <summary>Gets or sets the count of the relay's real answers at the last send.</summary>
        public long AnswersAtSend { get; set; }

        public DateTimeOffset? FirstStrike { get; set; }

        public bool Parked { get; set; }

        public DateTimeOffset LastTry { get; set; }

        /// <summary>
        /// Moves a time recorded after <paramref name="now"/> to <paramref name="now"/>. Kept where it was, a
        /// subscription would be parked, or a parked one tried, as much later as the clock went back.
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
