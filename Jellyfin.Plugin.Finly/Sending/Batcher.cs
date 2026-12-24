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
/// pushes-per-hour limit (PROTOCOL.md § 12.4 and § 12.5). The batch goes to an <see cref="IBatchSender"/>, and each
/// request's answers are applied as they arrive (§ 12.6). One run at a time.
/// </summary>
/// <remarks>
/// A run holds the batcher's lock, so nothing else is sent until it ends. It never waits more than
/// <see cref="LongestWaitInLine"/> at a time for a pair to send again: a pair asked to wait longer goes back to its
/// subscription's pending titles, and a later run sends it.
/// </remarks>
public sealed class Batcher
{
    /// <summary>
    /// How many times a subscription's titles are sent again after an <c>again</c>, before they wait for its next
    /// slot (PROTOCOL.md § 12.6).
    /// </summary>
    public const int MaxResends = 3;

    /// <summary>
    /// The longest <c>retryAfter</c> a re-send waits out: the longest the protocol names (Apple's
    /// <c>TooManyRequests</c>). Titles asked to wait longer wait for their subscription's next slot instead.
    /// </summary>
    public static readonly TimeSpan LongestRetryAfter = TimeSpan.FromSeconds(1200);

    /// <summary>
    /// The longest <c>retryAfter</c> a run waits out itself, holding up everything else. Past it, the run goes on
    /// without the pair.
    /// </summary>
    public static readonly TimeSpan LongestWaitInLine = TimeSpan.FromSeconds(5);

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
    private readonly Parking _parking = new();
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
    /// Gets when a subscription held by pacing, by a send that didn't go through, or by parking may next be sent,
    /// as of the last run, or <c>null</c> when none waits.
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
    /// titles, and send every subscription that isn't held (PROTOCOL.md § 12.4 and § 12.5).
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
    /// A held subscription's time may have come: if one may now be sent, check every sign-in again, and send each
    /// subscription that may (PROTOCOL.md § 12.5). Either way <see cref="NextSlot"/> is worked out again, with the
    /// clock as it is now.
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

            if (EarliestSlot() is not { } slot || slot > _time.GetUtcNow())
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

    /// <summary>
    /// Sends every subscription that may be sent now, then again each one the relay asked for again within
    /// <see cref="LongestWaitInLine"/>, until none is left that the run should wait for (PROTOCOL.md § 12.6).
    /// </summary>
    private async Task SendDueAsync(IReadOnlyList<Subscription> subscriptions, CancellationToken cancellationToken)
    {
        while (true)
        {
            var inLine = await SendBatchAsync(subscriptions, cancellationToken).ConfigureAwait(false);
            if (inLine.Count == 0)
            {
                return;
            }

            // Each of these waits at most 5 seconds from its answer, so the last of them is at most 5 seconds away.
            var now = _time.GetUtcNow();
            var wait = inLine.Max(p => p.NotBefore(now)) - now;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait < LongestWaitInLine ? wait : LongestWaitInLine, _time, cancellationToken).ConfigureAwait(false);
            }

            // The wait is over even if the clock has since gone back.
            foreach (var pending in inLine)
            {
                pending.Release();
            }

            // What comes back is checked as anything is: sending is on, the sign-in is there, the user may be sent to.
            if (!_settings.Enabled)
            {
                _pending.Clear();
                return;
            }

            subscriptions = _subscriptions.Prune();
        }
    }

    /// <summary>
    /// Builds one batch from the pending titles of every subscription that may be sent now, hands it to the sender,
    /// and applies each request's answers as they arrive.
    /// </summary>
    /// <returns>The pending titles the relay asked for again soon enough that the run waits for them.</returns>
    private async Task<List<PendingTitles>> SendBatchAsync(IReadOnlyList<Subscription> subscriptions, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var live = new Dictionary<SignInKey, string>();
        foreach (var subscription in subscriptions)
        {
            live[SignInKey.Of(subscription)] = subscription.Handle;
        }

        foreach (var key in _pending.Keys.Where(k => !live.ContainsKey(k)).ToList())
        {
            _pending.Remove(key);
        }

        _pacing.Forget(live.Keys.ToHashSet(), now);
        _parking.Forget(live, now);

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

            // Built now, from the titles as they are now: a pair that comes back carries what was added meanwhile.
            batch.Add(new Delivery(subscription, pending.ToMessage()));
            _parking.Sent(key, subscription.Handle);
        }

        var inLine = new List<PendingTitles>();
        if (batch.Count == 0)
        {
            return inLine;
        }

        var tally = new Tally();
        var unanswered = new HashSet<Delivery>(batch, ReferenceEqualityComparer.Instance);
        var answers = Open(batch, cancellationToken);
        try
        {
            while (answers is not null && await NextAsync(answers, cancellationToken).ConfigureAwait(false) is { } request)
            {
                // Applied now, before the sender's next request: what the relay has answered stays answered,
                // whatever becomes of the rest of the batch.
                Apply(request, unanswered, tally, inLine);
            }
        }
        finally
        {
            if (answers is not null)
            {
                await CloseAsync(answers).ConfigureAwait(false);
            }
        }

        // What the sender never answered wasn't sent.
        var at = _time.GetUtcNow();
        foreach (var delivery in unanswered)
        {
            Keep(new DeliveryAnswer(delivery, DeliveryOutcome.NotSent), fromRelay: false, at, tally, inLine);
        }

        _logger.LogInformation(
            "Finly handed a batch of {Count} on: {Accepted} accepted, {Refused} refused, {Gone} gone, {NotSent} not sent",
            batch.Count,
            tally.Accepted,
            tally.Refused,
            tally.Gone,
            batch.Count - tally.Accepted - tally.Refused - tally.Gone);
        if (tally.Parked > 0)
        {
            _logger.LogInformation(
                "Finly parked {Count} subscriptions: for a day the relay asked for their pushes again while it answered others. Each is now tried once a day",
                tally.Parked);
        }

        if (tally.Through > 0)
        {
            _logger.LogInformation("Finly got through to {Count} parked subscriptions, which are sent to as usual again", tally.Through);
        }

        return inLine;
    }

    /// <summary>Hands the batch to the sender. A sender that fails sent nothing.</summary>
    private IAsyncEnumerator<RequestAnswers>? Open(List<Delivery> batch, CancellationToken cancellationToken)
    {
        try
        {
            return _sender.SendAsync(batch, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Finly couldn't send a batch: {Kind}", e.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// The next request's answers, or <c>null</c> when the sender has no more. A sender that fails sent nothing
    /// more: what it has answered stays applied. Only the server stopping ends it with an exception.
    /// </summary>
    private async Task<RequestAnswers?> NextAsync(IAsyncEnumerator<RequestAnswers> answers, CancellationToken cancellationToken)
    {
        try
        {
            return await answers.MoveNextAsync().ConfigureAwait(false) ? answers.Current : null;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Finly couldn't finish sending a batch: {Kind}", e.GetType().Name);
            return null;
        }
    }

    private async Task CloseAsync(IAsyncEnumerator<RequestAnswers> answers)
    {
        try
        {
            await answers.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Finly couldn't end a send cleanly: {Kind}", e.GetType().Name);
        }
    }

    /// <summary>Applies one request's answers (PROTOCOL.md § 12.6, step 4), and counts strikes (§ 12.5).</summary>
    private void Apply(RequestAnswers request, HashSet<Delivery> unanswered, Tally tally, List<PendingTitles> inLine)
    {
        var at = _time.GetUtcNow();
        if (request.Answers is not { } answers)
        {
            return;
        }

        // An answer for a delivery that isn't this batch's, or a second answer for one, counts for nothing.
        var mine = answers.Where(a => a.Delivery is not null && unanswered.Remove(a.Delivery)).ToList();

        // The relay's real answers first: an again in the same request is judged with them counted.
        if (request.FromRelay)
        {
            foreach (var answer in mine.Where(a => IsReal(a.Outcome)))
            {
                if (_parking.Answered(SignInKey.Of(answer.Delivery.Subscription)))
                {
                    tally.Through++;
                }
            }
        }

        foreach (var answer in mine)
        {
            var subscription = answer.Delivery.Subscription;
            var key = SignInKey.Of(subscription);
            switch (answer.Outcome)
            {
                case DeliveryOutcome.Accepted:
                    _pending.Remove(key);
                    _pacing.Count(key, at);
                    tally.Accepted++;
                    break;
                case DeliveryOutcome.Refused:
                    _pending.Remove(key);
                    tally.Refused++;
                    break;
                case DeliveryOutcome.Gone:
                    _pending.Remove(key);
                    _subscriptions.Delete(subscription);
                    tally.Gone++;
                    break;
                default:
                    Keep(answer, request.FromRelay, at, tally, inLine);
                    break;
            }
        }
    }

    /// <summary>
    /// A delivery wasn't sent: the relay was busy, not wrong. Its titles are kept, no push is counted, and they
    /// wait: a parked subscription for its next daily try, any other for the answer's <c>retryAfter</c>, or for its
    /// next slot once it has been sent again 3 times.
    /// </summary>
    private void Keep(DeliveryAnswer answer, bool fromRelay, DateTimeOffset at, Tally tally, List<PendingTitles> inLine)
    {
        var subscription = answer.Delivery.Subscription;
        var key = SignInKey.Of(subscription);
        if (!_pending.TryGetValue(key, out var pending))
        {
            return;
        }

        if (_parking.IsParked(key))
        {
            // One send, no re-send, and a day until the next.
            _parking.Tried(key, at);
            pending.Release();
            pending.Resends = 0;
            return;
        }

        if (fromRelay && answer.Outcome == DeliveryOutcome.Again && _parking.Again(key, subscription.Handle, at))
        {
            tally.Parked++;
            pending.Release();
            pending.Resends = 0;
            return;
        }

        if (answer.Outcome == DeliveryOutcome.Again && pending.Resends < MaxResends && answer.RetryAfter <= LongestRetryAfter)
        {
            pending.Resends++;
            pending.Hold(at, answer.RetryAfter);
            if (answer.RetryAfter <= LongestWaitInLine)
            {
                inLine.Add(pending);
            }

            return;
        }

        // The next slot, where the count of re-sends starts again.
        pending.Resends = 0;
        pending.Hold(at, Pacing.Gap);
    }

    private static bool IsReal(DeliveryOutcome outcome) =>
        outcome is DeliveryOutcome.Accepted or DeliveryOutcome.Refused or DeliveryOutcome.Gone;

    /// <summary>
    /// When the subscription may next be sent: the latest of its pacing slot, the wait its last send left, and, if
    /// it is parked, its next daily try.
    /// </summary>
    private DateTimeOffset SlotOf(SignInKey key, PendingTitles pending, DateTimeOffset now)
    {
        var slot = _pacing.NextSlot(key, now);
        var notBefore = pending.NotBefore(now);
        var nextTry = _parking.NextTry(key, now);
        slot = notBefore > slot ? notBefore : slot;
        return nextTry > slot ? nextTry : slot;
    }

    /// <summary>The earliest time any subscription with pending titles may be sent, or <c>null</c> when none has any.</summary>
    private DateTimeOffset? EarliestSlot()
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

        return next;
    }

    private void UpdateNextSlot()
    {
        var next = EarliestSlot();
        lock (_slotLock)
        {
            _nextSlot = next;
        }
    }

    /// <summary>One batch's counts, for its log lines.</summary>
    private sealed class Tally
    {
        public int Accepted { get; set; }

        public int Refused { get; set; }

        public int Gone { get; set; }

        public int Parked { get; set; }

        public int Through { get; set; }
    }
}
