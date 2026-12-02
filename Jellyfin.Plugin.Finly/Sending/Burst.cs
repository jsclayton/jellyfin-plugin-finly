namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>An item heard in a burst: its ID, and when it was first added. Nothing else is kept.</summary>
/// <param name="Id">The Jellyfin item ID.</param>
/// <param name="AddedAt">When it was first added.</param>
public readonly record struct HeardItem(Guid Id, DateTimeOffset AddedAt);

/// <summary>
/// The items added since the last burst ended, and the quiet wait (PROTOCOL.md § 12.3). A burst ends 120 seconds
/// after its last activity, or 15 minutes after its first add, whichever comes first. Thread-safe.
/// </summary>
public sealed class Burst
{
    /// <summary>How long a burst waits with no activity before it ends (PROTOCOL.md § 14).</summary>
    public static readonly TimeSpan QuietWait = TimeSpan.FromSeconds(120);

    /// <summary>How long after its first add a burst ends, however busy it still is (PROTOCOL.md § 14).</summary>
    public static readonly TimeSpan Cap = TimeSpan.FromMinutes(15);

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, DateTimeOffset> _items = new();
    private readonly List<Guid> _order = new();
    private DateTimeOffset _first;
    private DateTimeOffset _last;

    /// <summary>Gets when the current burst ends, or <c>null</c> when nothing is pending.</summary>
    public DateTimeOffset? EndsAt
    {
        get
        {
            lock (_lock)
            {
                return EndsAtLocked();
            }
        }
    }

    /// <summary>Gets how many items the current burst holds.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _items.Count;
            }
        }
    }

    /// <summary>An item was added: keep its ID, and restart the quiet wait. The first add starts a burst.</summary>
    /// <param name="id">The item ID.</param>
    /// <param name="now">The time now.</param>
    public void Add(Guid id, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_items.Count == 0)
            {
                _first = now;
                _last = now;
            }

            if (_items.TryAdd(id, now))
            {
                _order.Add(id);
            }

            _last = Later(_last, now);
        }
    }

    /// <summary>
    /// An item was updated. If it is in the burst, that is activity: its rating or tags may just have landed,
    /// so the quiet wait restarts. Any other item is ignored.
    /// </summary>
    /// <param name="id">The item ID.</param>
    /// <param name="now">The time now.</param>
    /// <returns>Whether the item is in the burst.</returns>
    public bool Touch(Guid id, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_items.ContainsKey(id))
            {
                return false;
            }

            _last = Later(_last, now);
            return true;
        }
    }

    /// <summary>
    /// Ends the burst if its time has come, and hands over its items in the order they were first added. Items
    /// added from then on start a new burst.
    /// </summary>
    /// <param name="now">The time now.</param>
    /// <returns>The burst's items, or <c>null</c> when no burst has ended.</returns>
    public IReadOnlyList<HeardItem>? TakeIfEnded(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (EndsAtLocked() is not { } endsAt || now < endsAt)
            {
                return null;
            }

            var items = _order.Select(id => new HeardItem(id, _items[id])).ToList();
            _items.Clear();
            _order.Clear();
            return items;
        }
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private DateTimeOffset? EndsAtLocked()
    {
        if (_items.Count == 0)
        {
            return null;
        }

        var quiet = _last + QuietWait;
        var cap = _first + Cap;
        return quiet < cap ? quiet : cap;
    }
}
