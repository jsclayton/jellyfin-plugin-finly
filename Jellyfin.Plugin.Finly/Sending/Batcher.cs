using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Subscriptions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Sending;

/// <summary>
/// Turns a burst of new items into one batch: who may see what, each subscription's pending titles, and the
/// pushes-per-hour limit (PROTOCOL.md § 12.4 and § 12.5). The batch goes to an <see cref="IBatchSender"/>.
/// One run at a time.
/// </summary>
public sealed class Batcher
{
    private readonly SubscriptionService _subscriptions;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IBatchSender _sender;
    private readonly FinlySettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<Batcher> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<SignInKey, PendingTitles> _pending = new();
    private readonly Pacing _pacing = new();
    private readonly Lock _slotLock = new();
    private DateTimeOffset? _nextSlot;

    /// <summary>Initializes a new instance of the <see cref="Batcher"/> class.</summary>
    /// <param name="subscriptions">The subscriptions.</param>
    /// <param name="library">Jellyfin's library, to read each item again.</param>
    /// <param name="users">Jellyfin's users.</param>
    /// <param name="sender">Seals and sends a batch.</param>
    /// <param name="settings">The plugin's settings: whether sending is on.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger. Nothing about an item, a user or a subscription is logged but counts.</param>
    public Batcher(
        SubscriptionService subscriptions,
        ILibraryManager library,
        IUserManager users,
        IBatchSender sender,
        FinlySettings settings,
        TimeProvider time,
        ILogger<Batcher> logger)
    {
        _subscriptions = subscriptions;
        _library = library;
        _users = users;
        _sender = sender;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Gets when a subscription held by pacing, or by a send that didn't go, may next be sent, or <c>null</c> when
    /// none waits.
    /// </summary>
    public DateTimeOffset? NextSlot
    {
        get
        {
            lock (_slotLock)
            {
                return _nextSlot;
            }
        }
    }

    /// <summary>
    /// A burst ended: read each item again, work out who may see it, add the titles to each subscription's pending
    /// titles, and send every subscription whose pacing allows it (PROTOCOL.md § 12.4).
    /// </summary>
    /// <param name="items">The burst's items, in the order they were first added.</param>
    /// <param name="cancellationToken">Stops the run when the server stops.</param>
    /// <returns>A task that ends with the run.</returns>
    public async Task EndBurstAsync(IReadOnlyList<HeardItem> items, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_settings.Enabled)
            {
                _pending.Clear();
                return;
            }

            var found = ReadAgain(items);
            var subscriptions = _subscriptions.Prune();
            var reached = 0;
            if (found.Count > 0)
            {
                foreach (var mine in subscriptions.GroupBy(s => s.UserId))
                {
                    if (FindUser(mine.Key) is not { } user)
                    {
                        continue;
                    }

                    var titles = VisibleTitles(found, user);
                    if (titles.Count == 0)
                    {
                        continue;
                    }

                    foreach (var subscription in mine)
                    {
                        var key = SignInKey.Of(subscription);
                        if (!_pending.TryGetValue(key, out var pending))
                        {
                            _pending[key] = pending = new PendingTitles();
                        }

                        pending.Add(titles);
                        reached++;
                    }
                }
            }

            _logger.LogDebug(
                "Finly heard {Items} new items, {Found} still there, with news for {Reached} subscriptions",
                items.Count,
                found.Count,
                reached);
            await SendDueAsync(subscriptions, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            UpdateNextSlot();
            _gate.Release();
        }
    }

    /// <summary>
    /// A held subscription's slot came: check every sign-in again, and send each subscription whose pacing now
    /// allows it (PROTOCOL.md § 12.5).
    /// </summary>
    /// <param name="cancellationToken">Stops the run when the server stops.</param>
    /// <returns>A task that ends with the run.</returns>
    public async Task SendHeldAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_settings.Enabled)
            {
                _pending.Clear();
                return;
            }

            if (_pending.Count == 0)
            {
                return;
            }

            await SendDueAsync(_subscriptions.Prune(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            UpdateNextSlot();
            _gate.Release();
        }
    }

    /// <summary>An item's title: a movie is itself; an episode, a season or a series is its series.</summary>
    /// <param name="item">The item, read again.</param>
    /// <returns>Its title, or <c>null</c> when it is no kind the plugin lists, or its series isn't known.</returns>
    internal static Title? TitleOf(BaseItem item) => item switch
    {
        Movie movie => new Title(TitleKind.Movie, movie.Id),
        Series series => new Title(TitleKind.Series, series.Id),
        Season season => SeriesTitle(season.SeriesId.Equals(Guid.Empty) ? season.FindSeriesId() : season.SeriesId),
        Episode episode => SeriesTitle(episode.SeriesId.Equals(Guid.Empty) ? episode.FindSeriesId() : episode.SeriesId),
        _ => null,
    };

    private static Title? SeriesTitle(Guid seriesId) =>
        seriesId.Equals(Guid.Empty) ? null : new Title(TitleKind.Series, seriesId);

    /// <summary>
    /// Reads each item again (PROTOCOL.md § 12.4, step 1). An item that is gone (10.11's transient "Season Unknown"),
    /// a virtual one (a missing episode Jellyfin made up from metadata), or one whose series isn't known is dropped.
    /// </summary>
    private List<(BaseItem Item, Title Title, DateTimeOffset AddedAt)> ReadAgain(IReadOnlyList<HeardItem> items)
    {
        var found = new List<(BaseItem, Title, DateTimeOffset)>(items.Count);
        foreach (var heard in items)
        {
            try
            {
                if (_library.GetItemById(heard.Id) is { IsVirtualItem: false } item && TitleOf(item) is { } title)
                {
                    found.Add((item, title, heard.AddedAt));
                }
            }
            catch (Exception e)
            {
                // One item that can't be read is dropped, not the burst.
                _logger.LogWarning("Finly couldn't read a new item again, so it is left out: {Kind}", e.GetType().Name);
            }
        }

        return found;
    }

    /// <summary>The user, unless they are gone or disabled: a lockout disables a user without ending their sign-ins.</summary>
    private User? FindUser(Guid userId)
    {
        var user = _users.GetUserById(userId);
        return user is null || user.HasPermission(PermissionKind.IsDisabled) ? null : user;
    }

    /// <summary>
    /// The titles this user may see, each with when its first visible item was added, in that order
    /// (PROTOCOL.md § 12.4, step 2.4). It stops past 24 titles: the message then says only <b>many</b>.
    /// </summary>
    private List<(Title Title, DateTimeOffset AddedAt)> VisibleTitles(List<(BaseItem Item, Title Title, DateTimeOffset AddedAt)> found, User user)
    {
        var titles = new List<(Title, DateTimeOffset)>();
        var seen = new HashSet<Title>();
        foreach (var (item, title, addedAt) in found)
        {
            // The items are in the order they were added, so a title's first visible item is its earliest.
            if (seen.Contains(title) || !IsVisible(item, user))
            {
                continue;
            }

            seen.Add(title);
            titles.Add((title, addedAt));
            if (titles.Count > PushMessage.MaxTitles)
            {
                break;
            }
        }

        return titles;
    }

    /// <summary>
    /// Whether the user may see the item: library access, the item's and its parents' ratings, and blocked and allowed
    /// tags, all in Jellyfin's one call. An item the check fails on is not visible.
    /// </summary>
    private bool IsVisible(BaseItem item, User user)
    {
        try
        {
            return item.IsVisibleStandalone(user);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Finly couldn't tell whether a user may see a new item, so it is left out: {Kind}", e.GetType().Name);
            return false;
        }
    }

    private async Task SendDueAsync(IReadOnlyList<Subscription> subscriptions, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var live = subscriptions.Select(SignInKey.Of).ToHashSet();
        foreach (var key in _pending.Keys.Where(k => !live.Contains(k)).ToList())
        {
            _pending.Remove(key);
        }

        _pacing.Forget(live, now);

        var users = new Dictionary<Guid, User?>();
        var batch = new List<Delivery>();
        foreach (var subscription in subscriptions)
        {
            var key = SignInKey.Of(subscription);
            if (!_pending.TryGetValue(key, out var pending))
            {
                continue;
            }

            if (!users.TryGetValue(subscription.UserId, out var user))
            {
                users[subscription.UserId] = user = FindUser(subscription.UserId);
            }

            if (user is null)
            {
                _pending.Remove(key);
                continue;
            }

            if (SlotOf(key, pending, now) > now)
            {
                continue;
            }

            batch.Add(new Delivery(subscription, pending.ToMessage()));
        }

        if (batch.Count == 0)
        {
            return;
        }

        var outcomes = await SendAsync(batch, cancellationToken).ConfigureAwait(false);
        var at = _time.GetUtcNow();
        var counts = new int[4];
        for (var i = 0; i < batch.Count; i++)
        {
            var key = SignInKey.Of(batch[i].Subscription);
            var outcome = outcomes[i];
            counts[(int)outcome]++;
            switch (outcome)
            {
                case DeliveryOutcome.Accepted:
                    _pending.Remove(key);
                    _pacing.Count(key, at);
                    break;
                case DeliveryOutcome.Refused:
                    _pending.Remove(key);
                    break;
                case DeliveryOutcome.Gone:
                    _pending.Remove(key);
                    _subscriptions.Delete(batch[i].Subscription);
                    break;
                default:
                    // The relay was busy, not wrong: keep the titles for the next slot, and count no push.
                    if (_pending.TryGetValue(key, out var pending))
                    {
                        pending.NotBefore = at + Pacing.Gap;
                    }

                    break;
            }
        }

        _logger.LogInformation(
            "Finly handed a batch of {Count} on: {Accepted} accepted, {Refused} refused, {Gone} gone, {NotSent} not sent",
            batch.Count,
            counts[(int)DeliveryOutcome.Accepted],
            counts[(int)DeliveryOutcome.Refused],
            counts[(int)DeliveryOutcome.Gone],
            counts[(int)DeliveryOutcome.NotSent]);
    }

    /// <summary>Hands the batch to the sender. A sender that fails, or answers the wrong number, sent nothing.</summary>
    private async Task<IReadOnlyList<DeliveryOutcome>> SendAsync(List<Delivery> batch, CancellationToken cancellationToken)
    {
        try
        {
            var outcomes = await _sender.SendAsync(batch, cancellationToken).ConfigureAwait(false);
            if (outcomes.Count == batch.Count && outcomes.All(o => Enum.IsDefined(o)))
            {
                return outcomes;
            }

            _logger.LogWarning("Finly's sender answered {Answers} outcomes for {Count} deliveries, so none counts as sent", outcomes.Count, batch.Count);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Finly couldn't send a batch: {Kind}", e.GetType().Name);
        }

        return batch.Select(_ => DeliveryOutcome.NotSent).ToArray();
    }

    private DateTimeOffset SlotOf(SignInKey key, PendingTitles pending, DateTimeOffset now)
    {
        var slot = _pacing.NextSlot(key, now);
        return pending.NotBefore > slot ? pending.NotBefore : slot;
    }

    private void UpdateNextSlot()
    {
        var now = _time.GetUtcNow();
        DateTimeOffset? next = null;
        foreach (var (key, pending) in _pending)
        {
            var slot = SlotOf(key, pending, now);
            if (next is null || slot < next)
            {
                next = slot;
            }
        }

        lock (_slotLock)
        {
            _nextSlot = next;
        }
    }
}
