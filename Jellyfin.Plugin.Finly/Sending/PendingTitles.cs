namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// One subscription's titles that wait for its next push (PROTOCOL.md § 12.4, step 5, and § 12.5), in the order
/// they were first added. Past 24 it keeps only <b>many</b>. Not thread-safe: the batcher calls it under its lock.
/// </summary>
public sealed class PendingTitles
{
    private readonly List<Title> _titles = new();
    private readonly HashSet<Title> _seen = new();

    /// <summary>Gets a value indicating whether more titles are pending than a message lists.</summary>
    public bool Many { get; private set; }

    /// <summary>Gets when the first of the pending items was added.</summary>
    public DateTimeOffset FirstAddedAt { get; private set; } = DateTimeOffset.MaxValue;

    /// <summary>Gets or sets the earliest time a send may be tried again after one that wasn't sent.</summary>
    public DateTimeOffset NotBefore { get; set; } = DateTimeOffset.MinValue;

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

    /// <summary>The message for these titles.</summary>
    /// <returns>The message.</returns>
    public PushMessage ToMessage() => new(Many ? Array.Empty<Title>() : _titles.ToArray(), Many, FirstAddedAt);
}
