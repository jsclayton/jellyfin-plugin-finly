namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// One subscription's titles that wait for its next push (PROTOCOL.md § 12.4, step 5, and § 12.5), in the order
/// they were first added, and what a send that didn't go through left: a wait, and a count of re-sends. Past 24
/// titles it keeps only <b>many</b>. Not thread-safe: the batcher calls it under its lock.
/// </summary>
public sealed class PendingTitles
{
    private readonly List<Title> _titles = new();
    private readonly HashSet<Title> _seen = new();
    private DateTimeOffset _heldAt;
    private TimeSpan _heldFor;

    /// <summary>Gets a value indicating whether more titles are pending than a message lists.</summary>
    public bool Many { get; private set; }

    /// <summary>Gets when the first of the pending items was added.</summary>
    public DateTimeOffset FirstAddedAt { get; private set; } = DateTimeOffset.MaxValue;

    /// <summary>
    /// Gets or sets how many times these titles have been sent again since their subscription's last slot
    /// (PROTOCOL.md § 12.6, step 4).
    /// </summary>
    public int Resends { get; set; }

    /// <summary>Gets the titles, in the order they were first added. Empty when <see cref="Many"/> is set.</summary>
    public IReadOnlyList<Title> Titles => _titles;

    /// <summary>Adds titles a burst found. A title already pending keeps its place.</summary>
    /// <param name="titles">The titles, each with when its first item was added, in that order.</param>
    public void Add(IEnumerable<(Title Title, DateTimeOffset AddedAt)> titles)
    {
        foreach (var (title, addedAt) in titles)
        {
            if (addedAt < FirstAddedAt)
            {
                FirstAddedAt = addedAt;
            }

            if (Many || !_seen.Add(title))
            {
                continue;
            }

            _titles.Add(title);
            if (_titles.Count > PushMessage.MaxTitles)
            {
                // The app checks everything anyway; stop keeping the IDs.
                Many = true;
                _titles.Clear();
                _seen.Clear();
            }
        }
    }

    /// <summary>A send didn't go through: no send is tried again until <paramref name="wait"/> after it.</summary>
    /// <param name="at">When the answer arrived.</param>
    /// <param name="wait">How long to wait from then.</param>
    public void Hold(DateTimeOffset at, TimeSpan wait)
    {
        _heldAt = at;
        _heldFor = wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    /// <summary>Ends the wait a send left: the titles may be sent as soon as pacing allows.</summary>
    public void Release() => _heldFor = TimeSpan.Zero;

    /// <summary>
    /// The earliest time a send may be tried again after one that didn't go through: <paramref name="now"/> or
    /// earlier when it may be now. A wait that began later than <paramref name="now"/> (the clock went back) is
    /// moved to now, and stays there, so a clock change holds the titles for at most the wait itself.
    /// </summary>
    /// <param name="now">The time now.</param>
    /// <returns>The time.</returns>
    public DateTimeOffset NotBefore(DateTimeOffset now)
    {
        if (_heldFor == TimeSpan.Zero)
        {
            return DateTimeOffset.MinValue;
        }

        if (_heldAt > now)
        {
            _heldAt = now;
        }

        return _heldAt + _heldFor;
    }

    /// <summary>The message for these titles.</summary>
    /// <returns>The message.</returns>
    public PushMessage ToMessage() => new(Many ? Array.Empty<Title>() : _titles.ToArray(), Many, FirstAddedAt);
}
