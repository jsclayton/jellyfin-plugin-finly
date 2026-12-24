using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Finly.Configuration;
using Jellyfin.Plugin.Finly.Sending;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// New content becomes one batch for the people who can see it (PROTOCOL.md § 12.3 to § 12.5), with Jellyfin's own
/// items, users and visibility check.
/// </summary>
[Collection(JellyfinStatics.Name)]
public sealed class BatchTests : IDisposable
{
    private readonly NewsServer _server = new();

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task TwoHundredFileScanMakesOneBatch()
    {
        var ann = _server.Person("ann");
        var bea = _server.Person("bea");
        var annPhone = _server.Subscribe(ann, "ann-phone");
        var annPad = _server.Subscribe(ann, "ann-pad");
        var beaPhone = _server.Subscribe(bea, "bea-phone");
        var started = _server.Time.Now;

        // Ten new shows, each a series, a season and 20 episodes: 200 files, a file every half second.
        var shows = new List<Guid>();
        for (var s = 0; s < 10; s++)
        {
            var series = _server.Series(_server.Shows, "TV-14", "Show " + s);
            var season = _server.Season(series);
            shows.Add(series.Id);
            _server.Add(series, season);
            for (var e = 1; e <= 20; e++)
            {
                _server.Add(_server.Episode(season, e));
                _server.Advance(TimeSpan.FromSeconds(0.5));
                await _server.Tick();
            }
        }

        Assert.Empty(_server.Sender.Batches);
        Assert.Equal(220, _server.Listener.Burst.Count);

        await _server.Quiet();

        var batch = Assert.Single(_server.Sender.Batches);
        Assert.Equal(new[] { annPhone.Handle, annPad.Handle, beaPhone.Handle }, batch.Select(d => d.Subscription.Handle));
        foreach (var delivery in batch)
        {
            Assert.False(delivery.Message.Many);
            Assert.Equal(shows, delivery.Message.Titles.Select(t => t.Id));
            Assert.All(delivery.Message.Titles, t => Assert.Equal(TitleKind.Series, t.Kind));
            Assert.Equal(started, delivery.Message.FirstAddedAt);
        }

        // Nothing is pending, so nothing more is sent.
        Assert.Null(_server.Listener.Burst.EndsAt);
        Assert.Null(_server.Timer.DueAt);
        await _server.Quiet();
        Assert.Single(_server.Sender.Batches);
    }

    [Fact]
    public async Task TwoHundredMovieScanSaysManyInOneBatch()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        for (var i = 0; i < 200; i++)
        {
            _server.Add(_server.Movie(_server.Movies, "PG", "Movie " + i));
            _server.Advance(TimeSpan.FromSeconds(1));
        }

        await _server.Quiet();

        var delivery = Assert.Single(Assert.Single(_server.Sender.Batches));
        Assert.True(delivery.Message.Many);
        Assert.Empty(delivery.Message.Titles);
    }

    [Fact]
    public async Task UserWhoCantSeeTheItemGetsNothing()
    {
        var ann = _server.Person("ann");
        var bob = _server.Child("bob");
        var annPhone = _server.Subscribe(ann, "ann-phone");
        _server.Subscribe(bob, "bob-phone");

        // A G movie in Movies: bob may see only Kids.
        var movie = _server.Movie(_server.Movies, "G");
        _server.Add(movie);
        await _server.Quiet();

        var delivery = Assert.Single(Assert.Single(_server.Sender.Batches));
        Assert.Equal(annPhone.Handle, delivery.Subscription.Handle);
        Assert.Equal(new[] { new Title(TitleKind.Movie, movie.Id) }, delivery.Message.Titles);
    }

    [Fact]
    public async Task KidsRatingHidesAnRItem()
    {
        var ann = _server.Person("ann");
        var bob = _server.Child("bob");
        var annPhone = _server.Subscribe(ann, "ann-phone");
        var bobPhone = _server.Subscribe(bob, "bob-phone");

        var scary = _server.Movie(_server.Kids, "R", "Night Terror");
        var cartoon = _server.Movie(_server.Kids, "G", "Kids Day");
        _server.Add(scary, cartoon);
        await _server.Quiet();

        var batch = NewsServer.ByHandle(Assert.Single(_server.Sender.Batches));
        Assert.Equal(new[] { scary.Id, cartoon.Id }, batch[annPhone.Handle].Message.Titles.Select(t => t.Id));
        Assert.Equal(new[] { cartoon.Id }, batch[bobPhone.Handle].Message.Titles.Select(t => t.Id));
    }

    [Fact]
    public async Task RatingThatLandsAfterTheAddIsTheOneJudged()
    {
        var bob = _server.Child("bob");
        _server.Subscribe(bob, "bob-phone");

        // At the add, the scan hasn't read the NFO yet: no rating, so bob could see it.
        var scary = _server.Movie(_server.Kids, null, "Night Terror");
        _server.Add(scary);
        Assert.True(scary.IsVisibleStandalone(bob));

        // The rating lands a little later.
        _server.Advance(TimeSpan.FromSeconds(5));
        scary.OfficialRating = "R";
        _server.Library.Update(scary);
        await _server.Quiet();

        Assert.Empty(_server.Sender.Batches);
    }

    [Fact]
    public async Task EpisodeIsHiddenByItsSeriesRating()
    {
        var ann = _server.Person("ann");
        var bob = _server.Child("bob");
        var annPhone = _server.Subscribe(ann, "ann-phone");
        _server.Subscribe(bob, "bob-phone");

        // The episode and season have no rating of their own; the series is TV-MA.
        var series = _server.Library.Put(_server.Series(_server.Kids, "TV-MA", "Late Show"));
        var season = _server.Library.Put(_server.Season(series));
        var episode = _server.Episode(season);
        _server.Add(episode);
        await _server.Quiet();

        var delivery = Assert.Single(Assert.Single(_server.Sender.Batches));
        Assert.Equal(annPhone.Handle, delivery.Subscription.Handle);
        Assert.Equal(new[] { new Title(TitleKind.Series, series.Id) }, delivery.Message.Titles);
    }

    [Fact]
    public async Task HourlyLimitHoldsTitlesUntilTheNextSlot()
    {
        var annPhone = _server.Subscribe(_server.Person("ann"), "ann-phone");
        var start = _server.Time.Now;

        // Burst 1 ends at 2:00: sent.
        var first = _server.Movie(_server.Movies, "PG", "First");
        _server.Add(first);
        await _server.Quiet();
        Assert.Single(_server.Sender.Batches);
        var firstPush = _server.Time.Now;

        // Burst 2 ends at 7:00: held until 20 minutes after the first push.
        _server.Advance(TimeSpan.FromMinutes(3));
        var second = _server.Movie(_server.Movies, "PG", "Second");
        _server.Add(second);
        await _server.Quiet();
        Assert.Single(_server.Sender.Batches);
        Assert.Equal(firstPush + Pacing.Gap, _server.Batcher.NextSlot);
        Assert.Equal(firstPush + Pacing.Gap, _server.Timer.DueAt);

        // Burst 3 ends before the slot, and joins the held titles.
        _server.Advance(TimeSpan.FromMinutes(5));
        var third = _server.Movie(_server.Movies, "PG", "Third");
        _server.Add(third);
        await _server.Quiet();
        Assert.Single(_server.Sender.Batches);

        // A second early does nothing; the slot sends both, in the order they were added.
        _server.Time.Now = firstPush + Pacing.Gap - TimeSpan.FromSeconds(1);
        await _server.Tick();
        Assert.Single(_server.Sender.Batches);
        _server.Time.Now = firstPush + Pacing.Gap;
        await _server.Tick();
        var held = Assert.Single(_server.Sender.Batches[1]);
        Assert.Equal(annPhone.Handle, held.Subscription.Handle);
        Assert.Equal(new[] { second.Id, third.Id }, held.Message.Titles.Select(t => t.Id));
        Assert.Equal(start + TimeSpan.FromMinutes(5), held.Message.FirstAddedAt);

        // Two pushes in this hour: the next waits until an hour after the first.
        _server.Advance(TimeSpan.FromMinutes(1));
        var fourth = _server.Movie(_server.Movies, "PG", "Fourth");
        _server.Add(fourth);
        await _server.Quiet();
        Assert.Equal(2, _server.Sender.Batches.Count);
        Assert.Equal(firstPush + Pacing.Window, _server.Batcher.NextSlot);

        _server.Time.Now = firstPush + Pacing.Window - TimeSpan.FromSeconds(1);
        await _server.Tick();
        Assert.Equal(2, _server.Sender.Batches.Count);
        _server.Time.Now = firstPush + Pacing.Window;
        await _server.Tick();
        Assert.Equal(new[] { fourth.Id }, Assert.Single(_server.Sender.Batches[2]).Message.Titles.Select(t => t.Id));
    }

    [Fact]
    public async Task PacingIsPerSubscription()
    {
        var ann = _server.Person("ann");
        var annPhone = _server.Subscribe(ann, "ann-phone");
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        // A sign-in registered since then has had no push: it isn't held with the other.
        var annPad = _server.Subscribe(ann, "ann-pad");
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        Assert.Equal(annPad.Handle, Assert.Single(_server.Sender.Batches[1]).Subscription.Handle);
        Assert.NotNull(_server.Batcher.NextSlot);
        Assert.NotEqual(annPhone.Handle, annPad.Handle);
    }

    [Fact]
    public async Task TransientItemIsDropped()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");

        // 10.11 adds a "Season Unknown" that is gone by the time the burst ends.
        var series = _server.Library.Put(_server.Series(_server.Shows, "TV-14"));
        var unknown = _server.Season(series, 0);
        _server.Add(unknown);
        _server.Library.Items.Remove(unknown.Id);
        await _server.Quiet();
        Assert.Empty(_server.Sender.Batches);

        // With a movie in the same burst, only the movie is listed.
        var again = _server.Season(series, 0);
        var movie = _server.Movie(_server.Movies, "PG");
        _server.Add(again, movie);
        _server.Library.Items.Remove(again.Id);
        await _server.Quiet();
        Assert.Equal(new[] { movie.Id }, Assert.Single(Assert.Single(_server.Sender.Batches)).Message.Titles.Select(t => t.Id));
    }

    [Fact]
    public async Task VirtualEpisodeIsNotNewContent()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        var series = _server.Library.Put(_server.Series(_server.Shows, "TV-14"));
        var season = _server.Library.Put(_server.Season(series));
        var missing = _server.Episode(season);
        missing.IsVirtualItem = true;
        _server.Add(missing);
        Assert.Equal(0, _server.Listener.Burst.Count);
        await _server.Quiet();

        Assert.Empty(_server.Sender.Batches);
    }

    [Fact]
    public async Task ItemThatTurnsVirtualBeforeTheBurstEndsIsLeftOut()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        var series = _server.Library.Put(_server.Series(_server.Shows, "TV-14"));
        var season = _server.Library.Put(_server.Season(series));
        var episode = _server.Episode(season);
        _server.Add(episode);
        episode.IsVirtualItem = true;
        await _server.Quiet();

        Assert.Empty(_server.Sender.Batches);
    }

    [Fact]
    public async Task EpisodesAndSeasonsAreListedAsTheirSeriesInTheOrderAdded()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        var older = _server.Library.Put(_server.Series(_server.Shows, "TV-14", "Older"));
        var olderSeason = _server.Season(older, 3);
        var newer = _server.Series(_server.Shows, "TV-14", "Newer");
        var newerSeason = _server.Season(newer);
        var movie = _server.Movie(_server.Movies, "PG");

        // A new season of a show already there, a movie, then a new show: three titles.
        _server.Add(olderSeason, _server.Episode(olderSeason));
        _server.Add(movie);
        _server.Add(newer, newerSeason, _server.Episode(newerSeason), _server.Episode(olderSeason, 2));
        await _server.Quiet();

        Assert.Equal(
            new[] { new Title(TitleKind.Series, older.Id), new Title(TitleKind.Movie, movie.Id), new Title(TitleKind.Series, newer.Id) },
            Assert.Single(Assert.Single(_server.Sender.Batches)).Message.Titles);
    }

    [Fact]
    public async Task UpdateToAPendingItemRestartsTheQuietWait()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        var movie = _server.Movie(_server.Movies, "PG");
        var start = _server.Time.Now;
        _server.Add(movie);
        Assert.Equal(start + Burst.QuietWait, _server.Timer.DueAt);

        // Metadata lands at 1:30: the wait restarts. An update to an item outside the burst doesn't count.
        _server.Advance(TimeSpan.FromSeconds(90));
        _server.Library.Update(movie);
        _server.Library.Update(_server.Library.Put(_server.Movie(_server.Movies, "PG", "Old")));
        Assert.Equal(start + TimeSpan.FromSeconds(90) + Burst.QuietWait, _server.Timer.DueAt);

        _server.Advance(TimeSpan.FromSeconds(60));
        await _server.Tick();
        Assert.Empty(_server.Sender.Batches);

        _server.Advance(TimeSpan.FromSeconds(60));
        await _server.Tick();
        Assert.Single(_server.Sender.Batches);
    }

    [Fact]
    public async Task LongScanEndsItsBurstAfterFifteenMinutes()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        var start = _server.Time.Now;

        // An add every minute keeps the burst busy; it ends 15 minutes after its first add anyway.
        for (var i = 0; i < 15; i++)
        {
            _server.Add(_server.Movie(_server.Movies, "PG"));
            _server.Advance(TimeSpan.FromMinutes(1));
            await _server.Tick();
        }

        Assert.Equal(start + Burst.Cap, _server.Time.Now);
        var delivery = Assert.Single(Assert.Single(_server.Sender.Batches));
        Assert.Equal(15, delivery.Message.Titles.Count);

        // The next add starts a new burst.
        _server.Add(_server.Movie(_server.Movies, "PG"));
        Assert.Equal(1, _server.Listener.Burst.Count);
    }

    [Fact]
    public async Task DisabledUserGetsNothing()
    {
        var ann = _server.Person("ann");
        var cat = _server.Person("cat", user => user.SetPermission(PermissionKind.IsDisabled, true));
        var annPhone = _server.Subscribe(ann, "ann-phone");
        _server.Subscribe(cat, "cat-phone");

        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        Assert.Equal(annPhone.Handle, Assert.Single(Assert.Single(_server.Sender.Batches)).Subscription.Handle);
    }

    [Fact]
    public async Task SubscriptionWhoseSignInEndedIsDeletedNotSent()
    {
        var ann = _server.Person("ann");
        _server.Subscribe(ann, "ann-phone");
        var annPad = _server.Subscribe(ann, "ann-pad");
        _server.Devices.Rows.RemoveAll(r => r.DeviceId == "ann-phone");

        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        Assert.Equal(annPad.Handle, Assert.Single(Assert.Single(_server.Sender.Batches)).Subscription.Handle);
        Assert.Equal(1, _server.Subscriptions.Count);
    }

    [Fact]
    public async Task NothingIsSentWhileSendingIsOff()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Configuration.Enabled = false;
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        Assert.Empty(_server.Sender.Batches);

        // Turned back on, it sends only what is added from then.
        _server.Configuration.Enabled = true;
        var later = _server.Movie(_server.Movies, "PG");
        _server.Add(later);
        await _server.Quiet();
        Assert.Equal(new[] { later.Id }, Assert.Single(Assert.Single(_server.Sender.Batches)).Message.Titles.Select(t => t.Id));
    }

    [Fact]
    public async Task TheAdminSwitchStopsSendingAndTurnedBackOnSendsToTheSameSubscriptions()
    {
        var annPhone = _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Settings.Save(false);
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        Assert.Empty(_server.Sender.Batches);
        Assert.Equal(1, _server.Subscriptions.Count);

        _server.Settings.Save(true);
        var later = _server.Movie(_server.Movies, "PG");
        _server.Add(later);
        await _server.Quiet();
        var delivery = Assert.Single(Assert.Single(_server.Sender.Batches));
        Assert.Equal(annPhone.Handle, delivery.Subscription.Handle);
        Assert.Equal(new[] { later.Id }, delivery.Message.Titles.Select(t => t.Id));
    }

    [Fact]
    public async Task HeldTitlesAreDroppedWhenSendingIsTurnedOff()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        Assert.NotNull(_server.Batcher.NextSlot);

        _server.Configuration.Enabled = false;
        _server.Advance(Pacing.Gap);
        await _server.Tick();

        Assert.Single(_server.Sender.Batches);
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Fact]
    public async Task GoneDeletesTheSubscriptionAndRefusedKeepsIt()
    {
        var ann = _server.Person("ann");
        var annPhone = _server.Subscribe(ann, "ann-phone");
        var annPad = _server.Subscribe(ann, "ann-pad");
        _server.Sender.Answer = d => d.Subscription.Handle == annPhone.Handle ? DeliveryOutcome.Gone : DeliveryOutcome.Refused;

        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        Assert.Equal(1, _server.Subscriptions.Count);
        Assert.Null(_server.Batcher.NextSlot);

        // Refused counts no push: the pad's next news goes at once.
        _server.Sender.Answer = _ => DeliveryOutcome.Accepted;
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        Assert.Equal(annPad.Handle, Assert.Single(_server.Sender.Batches[1]).Subscription.Handle);
    }

    [Fact]
    public async Task NotSentKeepsTheTitlesForTheNextSlotAndCountsNoPush()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Sender.Answer = _ => DeliveryOutcome.NotSent;
        var first = _server.Movie(_server.Movies, "PG");
        _server.Add(first);
        await _server.Quiet();
        var tried = _server.Time.Now;
        Assert.Equal(tried + Pacing.Gap, _server.Batcher.NextSlot);

        _server.Sender.Answer = _ => DeliveryOutcome.Accepted;
        _server.Time.Now = tried + Pacing.Gap;
        await _server.Tick();
        Assert.Equal(new[] { first.Id }, Assert.Single(_server.Sender.Batches[1]).Message.Titles.Select(t => t.Id));

        // The first try counted no push, so after one accepted push the next waits only the 20-minute gap.
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        Assert.Equal(tried + Pacing.Gap + Pacing.Gap, _server.Batcher.NextSlot);
    }

    [Fact]
    public async Task BurstThatEndsDuringARunIsSentWhenTheRunEnds()
    {
        var ann = _server.Person("ann");
        _server.Subscribe(ann, "ann-phone");
        var first = _server.Movie(_server.Movies, "PG", "First");
        _server.Add(first);
        _server.Advance(Burst.QuietWait);

        // The first burst's run is in flight: the sender hasn't answered yet.
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Sender.Until = answer.Task;
        var run = _server.Tick();
        Assert.False(run.IsCompleted);

        // A second sign-in registers, and a second movie is added and goes quiet, all during that run. The timer
        // fires for it, and that tick returns at once: one run at a time.
        var annPad = _server.Subscribe(ann, "ann-pad");
        var second = _server.Movie(_server.Movies, "PG", "Second");
        _server.Add(second);
        _server.Advance(Burst.QuietWait);
        await _server.Tick();
        Assert.Single(_server.Sender.Batches);
        Assert.Equal(1, _server.Listener.Burst.Count);

        // When the run ends, the timer is set for the burst that ended meanwhile: at once.
        _server.Sender.Until = null;
        answer.SetResult();
        await run;
        Assert.Equal(_server.Time.Now, _server.Timer.DueAt);

        // The second movie wasn't lost. The phone just had a push, so it is held; the pad gets it now.
        await _server.Tick();
        var delivery = Assert.Single(_server.Sender.Batches[1]);
        Assert.Equal(annPad.Handle, delivery.Subscription.Handle);
        Assert.Equal(new[] { second.Id }, delivery.Message.Titles.Select(t => t.Id));
        Assert.Equal(0, _server.Listener.Burst.Count);
        Assert.Equal(_server.Time.Now + Pacing.Gap, _server.Batcher.NextSlot);
    }

    [Fact]
    public async Task AgainKeepsTheTitlesForItsRetryAfterAndCountsNoPush()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Sender.Answer = _ => DeliveryOutcome.Again;
        _server.Sender.RetryAfter = TimeSpan.FromMinutes(10);
        var first = _server.Movie(_server.Movies, "PG");
        _server.Add(first);
        await _server.Quiet();
        var tried = _server.Time.Now;
        Assert.Equal(tried + TimeSpan.FromMinutes(10), _server.Batcher.NextSlot);
        Assert.Equal(tried + TimeSpan.FromMinutes(10), _server.Timer.DueAt);

        // A second early does nothing; at its time it is sent, and no push was counted for the try.
        _server.Sender.Answer = _ => DeliveryOutcome.Accepted;
        _server.Time.Now = tried + TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1);
        await _server.Tick();
        Assert.Single(_server.Sender.Batches);
        _server.Time.Now = tried + TimeSpan.FromMinutes(10);
        await _server.Tick();
        Assert.Equal(new[] { first.Id }, Assert.Single(_server.Sender.Batches[1]).Message.Titles.Select(t => t.Id));
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Theory]
    [InlineData(1200, 1200)]
    [InlineData(1201, 1200)]
    [InlineData(86_400, 1200)]
    [InlineData(1199, 1199)]
    public async Task RetryAfterPastTheLongestGoesStraightToTheNextSlot(int retryAfter, int held)
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Sender.Answer = _ => DeliveryOutcome.Again;
        _server.Sender.RetryAfter = TimeSpan.FromSeconds(retryAfter);
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        Assert.Equal(_server.Time.Now + TimeSpan.FromSeconds(held), _server.Batcher.NextSlot);
    }

    [Fact]
    public async Task ClockThatGoesBackHoldsTitlesToSendAgainAtMostTheirWait()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Sender.Answer = _ => DeliveryOutcome.Again;
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        Assert.Equal(_server.Time.Now + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);

        // The clock goes back a day, and the timer fires when its 60 seconds are over: far too early by the clock.
        _server.Time.GoBack(TimeSpan.FromDays(1));
        _server.Advance(TimeSpan.FromSeconds(60));
        var now = _server.Time.Now;
        await _server.Tick();

        // Nothing is sent, and the wait is 60 seconds from now, not a day and 60 seconds.
        Assert.Single(_server.Sender.Batches);
        Assert.Equal(now + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);
        Assert.Equal(now + TimeSpan.FromSeconds(60), _server.Timer.DueAt);

        _server.Advance(TimeSpan.FromSeconds(60));
        await _server.Tick();
        Assert.Equal(2, _server.Sender.Batches.Count);
    }

    [Fact]
    public async Task SenderThatFailsPartWayKeepsWhatItAnswered()
    {
        var ann = _server.Person("ann");
        var annPhone = _server.Subscribe(ann, "ann-phone");
        var annPad = _server.Subscribe(ann, "ann-pad");
        _server.Sender.PerRequest = 1;
        _server.Sender.Answer = d => d.Subscription.Handle == annPhone.Handle ? DeliveryOutcome.Gone : DeliveryOutcome.Accepted;
        _server.Sender.FailureAfterTheFirstRequest = new InvalidOperationException("the sender broke");

        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        // The first request's gone is applied. The pad was never answered, so its titles wait for its next slot.
        Assert.Equal(1, _server.Subscriptions.Count);
        Assert.Equal(_server.Time.Now + Pacing.Gap, _server.Batcher.NextSlot);
        Assert.Contains(_server.BatcherLogger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        Assert.Contains(_server.BatcherLogger.Entries, e => e.Message.Contains("batch of 2 on: 0 accepted, 0 refused, 1 gone, 1 not sent", StringComparison.Ordinal));

        _server.Sender.FailureAfterTheFirstRequest = null;
        _server.Advance(Pacing.Gap);
        await _server.Tick();
        Assert.Equal(annPad.Handle, Assert.Single(_server.Sender.Batches[1]).Subscription.Handle);
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Fact]
    public async Task AnswersThatArentTheBatchsCountForNothing()
    {
        var ann = _server.Person("ann");
        var annPhone = _server.Subscribe(ann, "ann-phone");
        _server.Subscribe(ann, "ann-pad");
        var stranger = new Delivery(annPhone with { Handle = "a stranger" }, new PushMessage(new[] { new Title(TitleKind.Movie, Guid.NewGuid()) }, false, _server.Time.Now));

        // An answer for a delivery the batch never held, two for one delivery, an outcome that doesn't exist, a
        // request with no answers at all, and none for the pad.
        _server.Sender.Raw = batch => new[]
        {
            new RequestAnswers(new[] { new DeliveryAnswer(stranger, DeliveryOutcome.Gone), default }, true),
            new RequestAnswers(null!, true),
            new RequestAnswers(new[] { new DeliveryAnswer(batch[0], (DeliveryOutcome)99), new DeliveryAnswer(batch[0], DeliveryOutcome.Gone) }, true),
        };

        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        // Nobody is deleted, and both keep their titles for their next slot.
        Assert.Equal(2, _server.Subscriptions.Count);
        Assert.Equal(_server.Time.Now + Pacing.Gap, _server.Batcher.NextSlot);
        Assert.Contains(_server.BatcherLogger.Entries, e => e.Message.Contains("batch of 2 on: 0 accepted, 0 refused, 0 gone, 2 not sent", StringComparison.Ordinal));

        _server.Sender.Raw = null;
        _server.Advance(Pacing.Gap);
        await _server.Tick();
        Assert.Equal(2, _server.Sender.Batches[1].Count);
    }

    [Fact]
    public async Task AgainBesideAnAnswerTheRelayDidntGiveIsNoStrike()
    {
        var annPhone = _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Subscribe(_server.Person("bea"), "bea-phone");

        // The sender settles the request itself (a blob it couldn't seal, a request the relay refused whole): the
        // refusal beside the again says nothing about the relay.
        _server.Sender.FromRelay = false;
        _server.Sender.Answer = d => d.Subscription.Handle == annPhone.Handle ? DeliveryOutcome.Again : DeliveryOutcome.Refused;
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        _server.Advance(TimeSpan.FromHours(24));
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        Assert.Equal(2, _server.Sender.Batches[1].Count);
        Assert.DoesNotContain(_server.BatcherLogger.Entries, e => e.Message.StartsWith("Finly parked", StringComparison.Ordinal));
        Assert.Equal(_server.Time.Now + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);

        // The same two answers from the relay itself are strikes: the second, a day after the first, parks.
        _server.Sender.FromRelay = true;
        foreach (var hours in new[] { 1, 24 })
        {
            _server.Advance(TimeSpan.FromHours(hours));
            _server.Add(_server.Movie(_server.Movies, "PG"));
            await _server.Quiet();
        }

        Assert.Single(_server.BatcherLogger.Entries, e => e.Message.StartsWith("Finly parked", StringComparison.Ordinal));
        Assert.Equal(_server.Time.Now + Parking.Gap, _server.Batcher.NextSlot);
    }

    [Fact]
    public async Task AgainTheRelayDidntGiveIsNoStrikeWhateverItAnsweredOthers()
    {
        var annPhone = _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Subscribe(_server.Person("bea"), "bea-phone");

        // Two requests each time. The relay accepts bea's, and gives no usable answer to ann's (a 503, a timeout):
        // her again is the sender's own, and says nothing about her.
        _server.Sender.Raw = batch => new[]
        {
            new RequestAnswers(batch.Where(d => d.Subscription.Handle != annPhone.Handle).Select(d => new DeliveryAnswer(d, DeliveryOutcome.Accepted)).ToArray(), true),
            new RequestAnswers(batch.Where(d => d.Subscription.Handle == annPhone.Handle).Select(d => new DeliveryAnswer(d, DeliveryOutcome.Again, TimeSpan.FromSeconds(60))).ToArray(), false),
        };

        for (var day = 0; day <= 2; day++)
        {
            _server.Add(_server.Movie(_server.Movies, "PG"));
            await _server.Quiet();
            Assert.Equal(2, _server.Sender.Batches[^1].Count);
            Assert.Equal(_server.Time.Now + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);
            _server.Advance(TimeSpan.FromHours(24));
        }

        Assert.DoesNotContain(_server.BatcherLogger.Entries, e => e.Message.StartsWith("Finly parked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnswerTheRelayDidntGiveClearsNoStrike()
    {
        var annPhone = _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Subscribe(_server.Person("bea"), "bea-phone");
        DeliveryOutcome AgainForAnn(Delivery d) => d.Subscription.Handle == annPhone.Handle ? DeliveryOutcome.Again : DeliveryOutcome.Accepted;

        // A strike.
        _server.Sender.Answer = AgainForAnn;
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        // Half a day on, the sender itself drops ann's blob (the relay refused the request whole). That says
        // nothing about whether her pushes get through.
        _server.Advance(TimeSpan.FromHours(12));
        _server.Sender.FromRelay = false;
        _server.Sender.Answer = _ => DeliveryOutcome.Refused;
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        Assert.Null(_server.Batcher.NextSlot);

        // A strike a day after the first parks her: nothing cleared the first.
        _server.Time.Now += TimeSpan.FromHours(12) - Burst.QuietWait - Burst.QuietWait;
        _server.Sender.FromRelay = true;
        _server.Sender.Answer = AgainForAnn;
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        Assert.Single(_server.BatcherLogger.Entries, e => e.Message.StartsWith("Finly parked", StringComparison.Ordinal));
        Assert.Equal(_server.Time.Now + Parking.Gap, _server.Batcher.NextSlot);
    }

    [Fact]
    public async Task SenderThatThrowsSendsNothingAndKeepsTheTitles()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Sender.Failure = new HttpRequestException("no route");
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();

        Assert.Single(_server.Sender.Batches);
        Assert.Equal(_server.Time.Now + Pacing.Gap, _server.Batcher.NextSlot);
    }

    [Fact]
    public async Task EveryCallbackCatchesEverything()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");

        // An event with no arguments, or no item.
        _server.Library.RaiseAdded(null!);
        _server.Library.RaiseAdded(new ItemChangeEventArgs());
        _server.Listener.OnItemUpdated(null, null!);
        Assert.Equal(0, _server.Listener.Burst.Count);

        // Jellyfin's user lookup fails at the end of a burst: nothing escapes, and the error is logged.
        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.UserFailure = new InvalidOperationException("the database is locked");
        await _server.Quiet();
        Assert.Empty(_server.Sender.Batches);
        Assert.Contains(_server.Logger.Entries, e => e.Level == LogLevel.Error && e.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task FailedRunTriesAgainAMinuteLaterNotAtOnce()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.Quiet();
        var slot = _server.Batcher.NextSlot!.Value;

        // At the held slot, the user lookup fails. The titles are still due, but the timer waits a minute.
        _server.UserFailure = new InvalidOperationException("the database is locked");
        _server.Time.Now = slot;
        await _server.Tick();
        Assert.Single(_server.Sender.Batches);
        Assert.Equal(slot, _server.Batcher.NextSlot);
        Assert.Equal(slot + NewContentListener.AfterFailure, _server.Timer.DueAt);

        _server.UserFailure = null;
        _server.Time.Now = slot + NewContentListener.AfterFailure;
        await _server.Tick();
        Assert.Equal(2, _server.Sender.Batches.Count);
    }

    [Fact]
    public async Task ItemThatCantBeReadAgainIsLeftOut()
    {
        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.Library.Failure = new InvalidOperationException("the database is locked");
        await _server.Quiet();

        Assert.Empty(_server.Sender.Batches);
        Assert.DoesNotContain(_server.Logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task StartListensAndStopStops()
    {
        Assert.True(_server.Library.IsListened);
        await _server.Listener.StopAsync(CancellationToken.None);
        Assert.False(_server.Library.IsListened);

        _server.Subscribe(_server.Person("ann"), "ann-phone");
        _server.Add(_server.Movie(_server.Movies, "PG"));
        Assert.Equal(0, _server.Listener.Burst.Count);
    }

    [Fact]
    public async Task EverySignInOfAUserGetsTheSameTitles()
    {
        var ann = _server.Person("ann");
        for (var i = 0; i < 5; i++)
        {
            _server.Subscribe(ann, "device-" + i);
        }

        var movie = _server.Movie(_server.Movies, "PG");
        _server.Add(movie);
        await _server.Quiet();

        var batch = Assert.Single(_server.Sender.Batches);
        Assert.Equal(5, batch.Count);
        Assert.All(batch, d => Assert.Equal(new[] { movie.Id }, d.Message.Titles.Select(t => t.Id)));
    }

    [Fact]
    public async Task WithAFileFromALaterVersionABurstSendsNothingAndTouchesNothing()
    {
        var ann = _server.Person("ann");
        _server.Devices.SignIn(ann.Id, "ann-phone", 1, "t1");
        _server.Server.RestartWithFile(Files.Later);
        var before = _server.Server.FolderContents();
        Assert.True(_server.Configuration.Enabled);
        Assert.False(_server.Settings.Enabled);

        _server.Add(_server.Movie(_server.Movies, "PG", "One"), _server.Movie(_server.Movies, "PG", "Two"));
        await _server.Quiet();

        Assert.Empty(_server.Sender.Batches);
        Assert.Null(_server.Batcher.NextSlot);
        Assert.Equal(before, _server.Server.FolderContents());

        // Sending is off, so the burst is dropped where the batcher asks, before any item is read.
        Assert.Empty(_server.BatcherLogger.Entries);
    }
}
