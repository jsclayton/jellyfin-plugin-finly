using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Finly.Sending;
using Jellyfin.Plugin.Finly.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// A push the relay asks to send again (PROTOCOL.md § 12.5 and § 12.6), from the library to the wire: the plugin's
/// own listener, batcher and sender, a fake relay, and one clock whose waits block until the test moves it.
/// </summary>
[Collection(JellyfinStatics.Name)]
public sealed class SendAgainTests : IDisposable
{
    private const string RelayAddress = "https://relay.example/apns";
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private readonly NewsServer _server;
    private FakeRelay _relay = null!;
    private RelaySender? _sender;

    public SendAgainTests()
    {
        _server = new NewsServer(
            (settings, time) => _sender = new RelaySender(settings, time, NullLogger<RelaySender>.Instance, _relay = new FakeRelay(time)),
            RelayAddress);
        _server.Holding = () => _relay.Holding;
    }

    public void Dispose()
    {
        _server.Dispose();
        _sender?.Dispose();
    }

    [Fact]
    public async Task BurstThatEndsWhileAPairWaitsToBeSentAgainIsPostedAtOnce()
    {
        var annPhone = Subscribe(_server.Person("ann"), "ann-phone");
        var bobPhone = Subscribe(_server.Child("bob"), "bob-phone");
        AgainFor(annPhone);

        // Only ann may see the first movie. The relay asks for her pair again, in 60 seconds, for ever.
        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.RunFor(Burst.QuietWait);
        Assert.Equal(new[] { annPhone.Handle }, Handles(Assert.Single(_relay.Requests)));

        // A second burst, which bob may see too, ends while her pair still waits.
        await _server.RunFor(TimeSpan.FromSeconds(10));
        _server.Add(_server.Movie(_server.Kids, "G"));
        var ends = _server.Time.Now + Burst.QuietWait;
        await _server.RunTo(ends);

        var bobs = Assert.Single(_relay.Requests, r => Handles(r).Contains(bobPhone.Handle));
        Assert.Equal(ends, bobs.At);
        Assert.Equal(new[] { bobPhone.Handle }, Handles(bobs));
    }

    [Fact]
    public async Task FirstRequestsAnswersAreAppliedBeforeTheSecondIsPostedAndStayWhenItFails()
    {
        var phones = Phones(105);
        int? heldAtTheSecond = null;
        _relay.Answer = r =>
        {
            switch (_relay.Requests.Count)
            {
                case 1:
                    return FakeRelay.Answers(r.Pairs.Select((_, i) => i == 0 ? "gone" : "accepted"));
                case 2:
                    heldAtTheSecond = _server.Subscriptions.Count;
                    return FakeRelay.Status(HttpStatusCode.ServiceUnavailable);
                default:
                    return FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));
            }
        };

        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.Advance(Burst.QuietWait);
        var ended = await _server.Time.RunUpTo(_server.Tick(), TimeSpan.FromSeconds(5));

        // The gone subscription was deleted before the second request was posted.
        Assert.Equal(104, heldAtTheSecond);
        Assert.True(ended);
        Assert.Equal(new[] { 100, 5 }, _relay.Requests.Select(r => r.Pairs.Count));
        Assert.Equal(104, _server.Subscriptions.Count);
        Assert.Equal(104, _server.Store.Load().Count);

        // The second request's pairs come back, and nobody the relay accepted is sent the same titles twice.
        await _server.RunFor(TimeSpan.FromMinutes(30));
        Assert.Equal(3, _relay.Requests.Count);
        Assert.Equal(phones.Skip(100).Select(p => p.Handle), Handles(_relay.Requests[2]));
    }

    [Fact]
    public async Task FirstRequestsAnswersStayAppliedWhenTheServerStopsInTheSecond()
    {
        var phones = Phones(105);
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Answers(r.Pairs.Select((_, i) => i == 0 ? "gone" : "accepted"))
            : null;

        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.Advance(Burst.QuietWait);
        var tick = _server.Tick();
        await Until(() => _relay.Holding);

        // The server stops while the relay holds the second request.
        await _server.Listener.StopAsync(CancellationToken.None);
        await tick;
        Assert.Equal(1, _relay.Cancelled);

        // The gone subscription is deleted, in the file too.
        Assert.Equal(104, _server.Subscriptions.Count);
        Assert.Equal(104, _server.Store.Load().Count);

        // The accepted titles are no longer pending: only the second request's pairs are left to send.
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));
        await _server.Run(_server.Batcher.SendHeldAsync(CancellationToken.None));
        Assert.Equal(3, _relay.Requests.Count);
        Assert.Equal(phones.Skip(100).Select(p => p.Handle), Handles(_relay.Requests[2]));
    }

    [Fact]
    public async Task AgainWithFiveSecondsIsWaitedForInLine()
    {
        Subscribe(_server.Person("ann"), "ann-phone");
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Answers(r.Pairs.Select(_ => "again"), retryAfter: 5)
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.Advance(Burst.QuietWait);
        var tick = _server.Tick();

        // The run waits the 5 seconds itself: it hasn't ended, and nothing else can be sent meanwhile.
        Assert.False(await _server.Time.RunUpTo(tick, TimeSpan.FromSeconds(4)));
        Assert.Single(_relay.Requests);
        Assert.Equal(TimeSpan.FromSeconds(5), _server.Time.Next(t => t.IsWait)!.Length);

        await _server.Run(tick);
        Assert.Equal(2, _relay.Requests.Count);
        Assert.Equal(_relay.Requests[0].At + TimeSpan.FromSeconds(5), _relay.Requests[1].At);
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Fact]
    public async Task AgainWithSixSecondsGoesBackAndIsPostedAtItsTimeAndNotBefore()
    {
        Subscribe(_server.Person("ann"), "ann-phone");
        _relay.Answer = r => _relay.Requests.Count == 1
            ? FakeRelay.Answers(r.Pairs.Select(_ => "again"), retryAfter: 6)
            : FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));

        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.Advance(Burst.QuietWait);

        // The run ends without waiting the 6 seconds.
        Assert.True(await _server.Time.RunUpTo(_server.Tick(), TimeSpan.FromSeconds(5)));
        var first = Assert.Single(_relay.Requests);
        var at = first.At + TimeSpan.FromSeconds(6);
        Assert.Equal(at, _server.Batcher.NextSlot);
        Assert.Equal(at, _server.Timer.DueAt);

        await _server.RunTo(at - TimeSpan.FromMilliseconds(1));
        Assert.Single(_relay.Requests);

        await _server.RunTo(at);
        Assert.Equal(2, _relay.Requests.Count);
        Assert.Equal(at, _relay.Requests[1].At);
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Fact]
    public async Task ThreeResendsThenTheNextSlotThenThreeAgainEachBuiltAnew()
    {
        var ann = _server.Person("ann");
        var key = KeyPair.New();
        var phone = _server.Subscribe(ann, "ann-phone", key.Public);
        AgainFor(phone);

        var first = _server.Movie(_server.Movies, "PG", "First");
        _server.Add(first);
        await _server.RunFor(Burst.QuietWait);
        var start = _server.Time.Now;

        // A second movie's burst ends between the second re-send and the third.
        await _server.RunFor(TimeSpan.FromSeconds(10));
        var second = _server.Movie(_server.Movies, "PG", "Second");
        _server.Add(second);

        await _server.RunTo(start + TimeSpan.FromSeconds(180) + Pacing.Gap + TimeSpan.FromSeconds(180));

        // Three re-sends 60 seconds apart, the next slot 20 minutes after the last, and three more.
        var slot = 180 + (int)Pacing.Gap.TotalSeconds;
        Assert.Equal(
            new[] { 0, 60, 120, 180, slot, slot + 60, slot + 120, slot + 180 },
            _relay.Requests.Select(r => (int)(r.At - start).TotalSeconds));

        // Each is built and sealed when it is sent, from the titles pending then.
        for (var i = 0; i < _relay.Requests.Count; i++)
        {
            var (sealedAt, titles) = Opened(_relay.Requests[i], phone.Handle, key);
            Assert.Equal(_relay.Requests[i].At, sealedAt);
            Assert.Equal(i < 3 ? new[] { first.Id } : new[] { first.Id, second.Id }, titles);
        }
    }

    [Theory]
    [InlineData("the sign-in ended")]
    [InlineData("the user was disabled")]
    [InlineData("sending was turned off")]
    public async Task PairThatMayNoLongerBeSentWhenItComesBackIsntSent(string what)
    {
        var ann = _server.Person("ann");
        var phone = Subscribe(ann, "ann-phone");
        AgainFor(phone);

        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.RunFor(Burst.QuietWait);
        Assert.Single(_relay.Requests);

        switch (what)
        {
            case "the sign-in ended":
                _server.Devices.Rows.Clear();
                break;
            case "the user was disabled":
                ann.SetPermission(PermissionKind.IsDisabled, true);
                break;
            default:
                _server.Configuration.Enabled = false;
                break;
        }

        await _server.RunFor(TimeSpan.FromMinutes(30));

        Assert.Single(_relay.Requests);
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Theory]
    [InlineData("the sign-in ended")]
    [InlineData("the user was disabled")]
    [InlineData("sending was turned off")]
    public async Task PairThatMayNoLongerBeSentAfterItsWaitInLineIsntSent(string what)
    {
        var ann = _server.Person("ann");
        Subscribe(ann, "ann-phone");
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "again"), retryAfter: 5);

        // The run waits its 5 seconds in line.
        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.Advance(Burst.QuietWait);
        var run = _server.Tick();
        Assert.False(await _server.Time.RunUpTo(run, TimeSpan.FromSeconds(4)));
        Assert.Single(_relay.Requests);

        switch (what)
        {
            case "the sign-in ended":
                _server.Devices.Rows.Clear();
                break;
            case "the user was disabled":
                ann.SetPermission(PermissionKind.IsDisabled, true);
                break;
            default:
                _server.Configuration.Enabled = false;
                break;
        }

        // The same checks as at any send: nothing more is sent, and nothing is kept.
        await _server.Run(run);
        Assert.Single(_relay.Requests);
        Assert.Null(_server.Batcher.NextSlot);
        Assert.Equal(what == "the sign-in ended" ? 0 : 1, _server.Subscriptions.Count);
    }

    [Theory]
    [InlineData("a 503")]
    [InlineData("no connection")]
    [InlineData("an answer it can't read")]
    public async Task RequestWithNoUsableAnswerDoesntEndTheRunOrHoldItUp(string what)
    {
        var phones = Phones(105);
        _relay.Answer = r => _relay.Requests.Count != 1
            ? FakeRelay.Answers(r.Pairs.Select(_ => "accepted"))
            : what switch
            {
                "a 503" => FakeRelay.Status(HttpStatusCode.ServiceUnavailable),
                "no connection" => throw new HttpRequestException("no route"),
                _ => FakeRelay.Status(HttpStatusCode.OK, "not json"),
            };

        _server.Add(_server.Movie(_server.Movies, "PG"));
        _server.Advance(Burst.QuietWait);

        // The second request goes a second later, in the same run, and the run then ends: it doesn't wait the 60 seconds.
        Assert.True(await _server.Time.RunUpTo(_server.Tick(), TimeSpan.FromSeconds(5)));
        Assert.Equal(2, _relay.Requests.Count);
        var (first, second) = (_relay.Requests[0], _relay.Requests[1]);
        Assert.Equal(first.At + RelaySender.RequestGap, second.At);
        Assert.Equal(phones.Skip(100).Select(p => p.Handle), Handles(second));

        // The first request's pairs go back to their pending titles, and are posted 60 seconds after it.
        var at = first.At + TimeSpan.FromSeconds(60);
        Assert.Equal(at, _server.Batcher.NextSlot);
        await _server.RunTo(at);
        Assert.Equal(3, _relay.Requests.Count);
        Assert.Equal(at, _relay.Requests[2].At);
        Assert.Equal(phones.Take(100).Select(p => p.Handle), Handles(_relay.Requests[2]));
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Fact]
    public async Task PairWhoseTimeIsAlreadyPastWhenTheRunEndsIsSentAtOnce()
    {
        var phones = Phones(105);

        // The first request's pairs are asked for again in 6 seconds. The relay then holds the second request until
        // it times out, a minute later.
        _relay.Answer = r => _relay.Requests.Count switch
        {
            1 => FakeRelay.Answers(r.Pairs.Select(_ => "again"), retryAfter: 6),
            2 => null,
            _ => FakeRelay.Answers(r.Pairs.Select(_ => "accepted")),
        };

        _server.Add(_server.Movie(_server.Movies, "PG"));
        await _server.RunFor(Burst.QuietWait);
        var start = _server.Time.Now;
        await _server.RunFor(RelaySender.RequestGap + RelaySender.RequestTimeout);
        var ended = start + RelaySender.RequestGap + RelaySender.RequestTimeout;
        Assert.Equal(2, _relay.Requests.Count);
        Assert.Equal(1, _relay.Cancelled);

        // The run has ended, and the first pairs' time (6 seconds after the start) is long past: the slot is now,
        // the timer was set for now, and it has fired.
        Assert.Equal(ended, _server.Batcher.NextSlot);
        Assert.Null(_server.Timer.DueAt);

        // They go as soon as the second since the last request is over.
        await _server.RunFor(RelaySender.RequestGap);
        Assert.Equal(3, _relay.Requests.Count);
        Assert.Equal(ended + RelaySender.RequestGap, _relay.Requests[2].At);
        Assert.Equal(phones.Take(100).Select(p => p.Handle), Handles(_relay.Requests[2]));

        // The timed-out pairs come back a minute after their request ended.
        await _server.RunTo(ended + TimeSpan.FromSeconds(60));
        Assert.Equal(4, _relay.Requests.Count);
        Assert.Equal(ended + TimeSpan.FromSeconds(60), _relay.Requests[3].At);
        Assert.Equal(phones.Skip(100).Select(p => p.Handle), Handles(_relay.Requests[3]));
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Fact]
    public async Task StrikeADayAfterTheFirstParks()
    {
        var (stuck, _) = TwoPhones();

        // Both in one request: the relay accepts one and asks for the other again. That is a strike.
        var first = await News();
        Assert.Equal(first + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);
        Assert.Empty(ParkedLines());

        // The same, 24 hours later, parks it: no re-send, and the next try is a day away.
        var parkedAt = await NewsAt(first + Day);
        Assert.Equal(new[] { stuck.Handle, "handle-2" }, Handles(_relay.Requests[^1]));
        Assert.Single(ParkedLines());
        Assert.Equal(parkedAt + Day, _server.Batcher.NextSlot);
        Assert.Equal(parkedAt + Day, _server.Timer.DueAt);
    }

    [Fact]
    public async Task StrikeAMinuteShortOfADayDoesntPark()
    {
        TwoPhones();
        var first = await News();

        var second = await NewsAt(first + Day - TimeSpan.FromMinutes(1));
        Assert.Empty(ParkedLines());
        Assert.Equal(second + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);

        // The first strike still counts: the next one is more than a day after it.
        var third = await NewsAt(first + Day + TimeSpan.FromMinutes(30));
        Assert.Single(ParkedLines());
        Assert.Equal(third + Day, _server.Batcher.NextSlot);
    }

    [Fact]
    public async Task RealAnswerInBetweenClearsTheStrikes()
    {
        var (stuck, _) = TwoPhones();
        var first = await News();

        // Twelve hours on, the relay accepts it.
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));
        await NewsAt(first + TimeSpan.FromHours(12));
        Assert.Null(_server.Batcher.NextSlot);

        // A day after the first strike, this strike is the first again.
        AgainFor(stuck);
        var second = await NewsAt(first + Day);
        Assert.Empty(ParkedLines());
        Assert.Equal(second + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);

        var third = await NewsAt(second + Day);
        Assert.Single(ParkedLines());
        Assert.Equal(third + Day, _server.Batcher.NextSlot);
    }

    [Fact]
    public async Task OnlySubscriptionAskedAgainADayApartKeepsItsCountOfResendsAndNeverParks()
    {
        var phone = Subscribe(_server.Person("ann"), "ann-phone");
        AgainFor(phone);

        // The relay answers nobody else, so none of these is a strike. Each is sent again 60 seconds later, and
        // after the third re-send the titles wait for the next slot, as anyone's do.
        var at = await News();
        Assert.Equal(at + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);
        foreach (var wait in new[] { TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), Pacing.Gap, TimeSpan.FromSeconds(60) })
        {
            at = await NewsAt(at + Day);
            Assert.Equal(new[] { phone.Handle }, Handles(_relay.Requests[^1]));
            Assert.Equal(at + wait, _server.Batcher.NextSlot);
        }

        Assert.Empty(ParkedLines());
    }

    [Fact]
    public async Task SubscriptionAskedAgainWhileAnotherGetsThroughIsParkedAtTheFirstStrikeADayOn()
    {
        var (stuck, fine) = TwoPhones();

        // A movie every 7 hours and some, for as long as the test runs, and time passes as on a server: the
        // listener's own timer fires each run. The stuck phone goes round on its own (three re-sends a minute apart,
        // then its next slot), and its time never falls on a burst's end.
        var every = TimeSpan.FromSeconds(25_987);
        var start = _server.Time.Now;
        var first = start + Burst.QuietWait;
        for (var burst = 0; burst < 4; burst++)
        {
            _server.Add(_server.Movie(_server.Movies, "G"));
            await _server.RunTo(start + (every * (burst + 1)));
        }

        // Four bursts, the last under 22 hours after the first: the other phone got through each time, and the
        // stuck one was asked for again each time it was sent. Nobody is parked yet.
        Assert.Equal(4, _relay.Requests.Count(r => Handles(r).Contains(fine.Handle)));
        Assert.Empty(ParkedLines());

        // The fifth burst ends 28 hours and some after the first. The stuck phone is held, so it isn't in that batch.
        _server.Add(_server.Movie(_server.Movies, "G"));
        await _server.RunFor(Burst.QuietWait);
        var fifth = _server.Time.Now;
        Assert.True(fifth - first >= Day);
        Assert.Equal(new[] { fine.Handle }, Handles(_relay.Requests[^1]));
        Assert.Empty(ParkedLines());

        // Its next send is on its own, and is asked for again: the relay has answered someone else since its last
        // one, a day and more after the first time that happened. It is parked.
        var before = _relay.Requests.Count;
        await _server.RunFor(Pacing.Gap + TimeSpan.FromMinutes(4));
        Assert.Single(ParkedLines());
        Assert.Equal(before + 1, _relay.Requests.Count);
        Assert.Equal(new[] { stuck.Handle }, Handles(_relay.Requests[^1]));
        var parkedAt = _relay.Requests[^1].At;
        Assert.Equal(parkedAt + Day, _server.Batcher.NextSlot);

        // Only the first request ever held both phones.
        Assert.Single(_relay.Requests, r => r.Pairs.Count > 1);

        // From then on it is tried once a day, whatever else is sent.
        _server.Add(_server.Movie(_server.Movies, "G"));
        await _server.RunTo(parkedAt + Day - TimeSpan.FromSeconds(1));
        Assert.Equal(0, _relay.Requests.Skip(before + 1).Count(r => Handles(r).Contains(stuck.Handle)));
        await _server.RunTo(parkedAt + Day + Day - TimeSpan.FromSeconds(1));
        Assert.Equal(1, _relay.Requests.Skip(before + 1).Count(r => Handles(r).Contains(stuck.Handle)));
        Assert.Single(ParkedLines());
        Assert.Equal(2, _server.Subscriptions.Count);
    }

    [Fact]
    public async Task OnlySubscriptionOnTheServerIsNeverParked()
    {
        var phone = Subscribe(_server.Person("ann"), "ann-phone");
        AgainFor(phone);

        // A week of movies, each asked for again every time: there is nobody else for the relay to answer.
        var every = TimeSpan.FromSeconds(25_987);
        var start = _server.Time.Now;
        for (var burst = 0; _server.Time.Now - start < TimeSpan.FromDays(7); burst++)
        {
            _server.Add(_server.Movie(_server.Movies, "G"));
            await _server.RunTo(start + (every * (burst + 1)));
        }

        Assert.Empty(ParkedLines());
        Assert.True(_relay.Requests.Count > 1_000);

        // It is still sent as anyone is: again within its next slot.
        var sent = _relay.Requests.Count;
        await _server.RunFor(Pacing.Gap + TimeSpan.FromMinutes(4));
        Assert.True(_relay.Requests.Count > sent);
    }

    [Fact]
    public async Task TwoSubscriptionsBothAskedAgainForTwoDaysParkNeither()
    {
        var ann = Subscribe(_server.Person("ann"), "ann-phone");
        var bea = Subscribe(_server.Person("bea"), "bea-phone");
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "again"), retryAfter: 60);

        // The relay answers every request, and never with a real answer for anyone.
        var every = TimeSpan.FromSeconds(25_987);
        var start = _server.Time.Now;
        for (var burst = 0; _server.Time.Now - start < TimeSpan.FromDays(2); burst++)
        {
            _server.Add(_server.Movie(_server.Movies, "G"));
            await _server.RunTo(start + (every * (burst + 1)));
        }

        Assert.Empty(ParkedLines());
        Assert.All(_relay.Requests, r => Assert.Equal(new[] { ann.Handle, bea.Handle }, Handles(r)));
        Assert.True(_relay.Requests.Count > 400);
    }

    [Fact]
    public async Task AnswerBeforeTheSubscriptionsPreviousSendIsNoStrike()
    {
        var (stuck, fine) = TwoPhones();

        // One movie. The other phone gets through, and the stuck one is asked for again: a strike.
        _server.Add(_server.Movie(_server.Movies, "G"));
        await _server.RunFor(Burst.QuietWait);
        var first = _server.Time.Now;
        Assert.Equal(new[] { stuck.Handle, fine.Handle }, Handles(_relay.Requests[0]));

        // For 30 hours nothing else is added. The stuck phone is sent on its own, again and again, and the relay
        // answers nobody else: the answer the other phone got is older than the stuck one's previous send, so none
        // of these is a strike, a day after the first or not.
        await _server.RunTo(first + TimeSpan.FromHours(30));
        Assert.True(_relay.Requests.Count > 200);
        Assert.All(_relay.Requests.Skip(1), r => Assert.Equal(new[] { stuck.Handle }, Handles(r)));
        Assert.Empty(ParkedLines());

        // Another movie, and the other phone gets through again. The stuck one's next send is a strike, a day and
        // more after its first: it is parked.
        _server.Add(_server.Movie(_server.Movies, "G"));
        await _server.RunFor(Burst.QuietWait);
        Assert.Equal(new[] { fine.Handle }, Handles(_relay.Requests[^1]));
        Assert.Empty(ParkedLines());
        await _server.RunFor(Pacing.Gap + TimeSpan.FromMinutes(4));
        Assert.Equal(new[] { stuck.Handle }, Handles(_relay.Requests[^1]));
        Assert.Single(ParkedLines());
    }

    [Fact]
    public async Task RelayThatIsDownForTwoDaysParksNobody()
    {
        var (stuck, fine) = TwoPhones();
        _relay.Answer = _ => FakeRelay.Status(HttpStatusCode.BadGateway);

        var at = await News();
        for (var day = 1; day <= 2; day++)
        {
            at = await NewsAt(at + Day);
            Assert.Equal(at + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);
        }

        Assert.Empty(ParkedLines());

        // The relay comes back: both are sent when their 60 seconds are over, as anyone is.
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));
        await _server.RunFor(TimeSpan.FromSeconds(60));
        Assert.Equal(new[] { stuck.Handle, fine.Handle }, Handles(_relay.Requests[^1]));
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Fact]
    public async Task ParkedSubscriptionIsTriedOnceADayWithNoResendAndIsStillRegistered()
    {
        var (stuck, _) = TwoPhones();
        var parkedAt = await Park();
        var sent = _relay.Requests.Count;

        // Nothing for a day, then one request, and nothing for another day.
        await _server.RunTo(parkedAt + Day - TimeSpan.FromSeconds(1));
        Assert.Equal(sent, _relay.Requests.Count);

        await _server.RunTo(parkedAt + Day + Day - TimeSpan.FromSeconds(1));
        Assert.Equal(sent + 1, _relay.Requests.Count);
        Assert.Equal(parkedAt + Day, _relay.Requests[^1].At);
        Assert.Equal(new[] { stuck.Handle }, Handles(_relay.Requests[^1]));

        await _server.RunTo(parkedAt + Day + Day);
        Assert.Equal(sent + 2, _relay.Requests.Count);

        // It is still registered, and the admin page still counts it.
        Assert.Equal(2, _server.Subscriptions.Count);
        Assert.Equal(2, _server.Admin().Json.GetProperty("subscriptions").GetInt32());
        Assert.Single(ParkedLines());
    }

    [Fact]
    public async Task ParkedSubscriptionThatGetsThroughIsBackToNormal()
    {
        var (stuck, fine) = TwoPhones();
        var parkedAt = await Park();
        var movies = Opened(_relay.Requests[^1], stuck.Handle, StuckKey).Titles;

        // At its daily try the relay accepts it, with every title it kept.
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));
        await _server.RunTo(parkedAt + Day);
        Assert.Equal(new[] { stuck.Handle }, Handles(_relay.Requests[^1]));
        Assert.Equal(movies, Opened(_relay.Requests[^1], stuck.Handle, StuckKey).Titles);
        Assert.Single(ThroughLines());
        Assert.Null(_server.Batcher.NextSlot);

        // From then on it is sent as anyone is: an again is sent again 60 seconds later, not a day.
        AgainFor(stuck);
        var at = await NewsAt(parkedAt + Day + TimeSpan.FromHours(1));
        Assert.Equal(new[] { stuck.Handle, fine.Handle }, Handles(_relay.Requests[^1]));
        Assert.Equal(at + TimeSpan.FromSeconds(60), _server.Batcher.NextSlot);
        Assert.Single(ParkedLines());
    }

    [Fact]
    public async Task NewHandleStartsClean()
    {
        var (stuck, fine) = TwoPhones();
        var parkedAt = await Park();

        // The app registers the same sign-in again, with a new handle.
        var renewed = _server.Subscriptions.Register(new SignIn(stuck.UserId, stuck.DeviceId, stuck.DeviceRowId), "handle-new", stuck.PublicKey, 1)!;

        // The next news goes to it at once, with what was kept, not at the old handle's daily try.
        var at = await NewsAt(parkedAt + TimeSpan.FromHours(1));
        Assert.Equal(new[] { renewed.Handle, fine.Handle }, Handles(_relay.Requests[^1]));
        Assert.Equal(at, _relay.Requests[^1].At);
        Assert.Equal(3, Opened(_relay.Requests[^1], renewed.Handle, StuckKey).Titles.Count);
        Assert.Null(_server.Batcher.NextSlot);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    public async Task ClockThatGoesBackDoesntParkEarlyOrADayLate(int hours)
    {
        var (stuck, _) = TwoPhones();
        await News();

        // The clock goes back, and the plugin looks. A strike then is not a day after the first, however the two
        // times compare. (The other phone's last push now looks too recent for it to be sent, so a third joins.)
        _server.Time.GoBack(TimeSpan.FromHours(hours));
        await _server.Run(_server.Tick());
        var cat = Subscribe(_server.Person("cat"), "cat-phone");
        var look = await News();
        Assert.Equal(new[] { stuck.Handle, cat.Handle }, Handles(_relay.Requests[^1]));
        Assert.Empty(ParkedLines());

        // The first strike now counts from there: 23 hours on is too soon, and 24 hours on parks.
        await NewsAt(look + TimeSpan.FromHours(23));
        Assert.Empty(ParkedLines());

        var parkedAt = await NewsAt(look + Day);
        Assert.Single(ParkedLines());
        Assert.Equal(parkedAt + Day, _server.Batcher.NextSlot);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    public async Task ClockThatGoesBackHoldsAParkedOneAtMostADay(int hours)
    {
        var (stuck, _) = TwoPhones();
        var parkedAt = await Park();
        var sent = _relay.Requests.Count;

        // The clock goes back, and the plugin looks: the next try is a day from now, not a day from the old time.
        _server.Time.GoBack(TimeSpan.FromHours(hours));
        var now = _server.Time.Now;
        Assert.Equal(parkedAt - TimeSpan.FromHours(hours), now);
        await _server.Run(_server.Tick());
        Assert.Equal(sent, _relay.Requests.Count);
        Assert.Equal(now + Day, _server.Batcher.NextSlot);
        Assert.Equal(now + Day, _server.Timer.DueAt);

        await _server.RunTo(now + Day - TimeSpan.FromSeconds(1));
        Assert.Equal(sent, _relay.Requests.Count);

        // (A request is never less than a second after the last one ended, by the clock as it is now.)
        await _server.RunTo(now + Day + RelaySender.RequestGap);
        Assert.Equal(sent + 1, _relay.Requests.Count);
        Assert.InRange(_relay.Requests[^1].At, now + Day, now + Day + RelaySender.RequestGap);
        Assert.Equal(new[] { stuck.Handle }, Handles(_relay.Requests[^1]));
    }

    [Fact]
    public async Task SubscriptionsFileIsTheSameAfterStrikesAndAParking()
    {
        TwoPhones();
        var before = File.ReadAllBytes(_server.Store.FilePath);
        var written = File.GetLastWriteTimeUtc(_server.Store.FilePath);

        var parkedAt = await Park();
        await _server.RunTo(parkedAt + Day + Day);

        Assert.Single(ParkedLines());
        Assert.Equal(before, File.ReadAllBytes(_server.Store.FilePath));
        Assert.Equal(written, File.GetLastWriteTimeUtc(_server.Store.FilePath));
        Assert.Equal(new[] { SubscriptionStore.FileName }, Directory.GetFiles(Path.GetDirectoryName(_server.Store.FilePath)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ParkingIsLoggedWithCountsOnlyAndEachBatchLineAddsUp()
    {
        var (stuck, fine) = TwoPhones();
        var parkedAt = await Park();
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(_ => "accepted"));
        await _server.RunTo(parkedAt + Day);

        // One line when it is parked, and one when it gets through.
        Assert.Contains("1 ", Assert.Single(ParkedLines()), StringComparison.Ordinal);
        Assert.Contains("1 ", Assert.Single(ThroughLines()), StringComparison.Ordinal);

        // Nothing says which subscription, sign-in or person.
        var names = new[] { stuck, fine }.SelectMany(s => new[] { s.Handle, s.DeviceId, s.UserId.ToString("N"), s.UserId.ToString("D") }).ToList();
        Assert.All(_server.BatcherLogger.Entries, e => Assert.All(names, n => Assert.DoesNotContain(n, e.Message, StringComparison.OrdinalIgnoreCase)));

        // Every batch has its line, and the line's counts add up to the batch.
        var lines = _server.BatcherLogger.Entries
            .Select(e => Regex.Match(e.Message, @"handed a batch of (\d+) on: (\d+) accepted, (\d+) refused, (\d+) gone, (\d+) not sent"))
            .Where(m => m.Success)
            .Select(m => m.Groups.Values.Skip(1).Select(g => int.Parse(g.Value, CultureInfo.InvariantCulture)).ToArray())
            .ToList();
        Assert.Equal(_relay.Requests.Count, lines.Count);
        Assert.Equal(_relay.Requests.Select(r => r.Pairs.Count), lines.Select(l => l[0]));
        Assert.All(lines, l => Assert.Equal(l[0], l[1] + l[2] + l[3] + l[4]));
        Assert.Equal(new[] { 2, 2, 1 }, lines.Select(l => l[0]));
        Assert.Equal(new[] { 1, 1, 0 }, lines.Select(l => l[4]));
    }

    private KeyPair StuckKey { get; } = KeyPair.New();

    /// <summary>A sign-in with a subscription to a key of its own.</summary>
    private Subscription Subscribe(User user, string deviceId) => _server.Subscribe(user, deviceId, KeyPair.New().Public);

    /// <summary>As many people, each with one phone, who may see everything.</summary>
    private List<Subscription> Phones(int count) =>
        Enumerable.Range(0, count).Select(i => Subscribe(_server.Person("person-" + i), "phone-" + i)).ToList();

    /// <summary>The relay asks for this subscription's pair again, in 60 seconds, every time, and accepts every other.</summary>
    private void AgainFor(Subscription subscription) =>
        _relay.Answer = r => FakeRelay.Answers(r.Pairs.Select(p => p.Handle == subscription.Handle ? "again" : "accepted"), retryAfter: 60);

    /// <summary>Two people's phones: the relay asks for the first one's pair again every time, and accepts the other's.</summary>
    private (Subscription Stuck, Subscription Fine) TwoPhones()
    {
        var stuck = _server.Subscribe(_server.Person("ann"), "ann-phone", StuckKey.Public);
        var fine = Subscribe(_server.Person("bea"), "bea-phone");
        AgainFor(stuck);
        return (stuck, fine);
    }

    /// <summary>A movie everyone may see is added, and its burst ends now: the timer fires, and the run goes to its end.</summary>
    /// <returns>When the burst ended.</returns>
    private async Task<DateTimeOffset> News()
    {
        _server.Add(_server.Movie(_server.Movies, "G"));
        _server.Advance(Burst.QuietWait);
        var at = _server.Time.Now;
        Assert.True(await _server.Time.RunUpTo(_server.Tick(), TimeSpan.FromSeconds(5)));
        return at;
    }

    /// <summary><see cref="News"/>, with the burst ending at this time. Nothing else happens until then.</summary>
    private Task<DateTimeOffset> NewsAt(DateTimeOffset at)
    {
        _server.Time.Now = at - Burst.QuietWait;
        return News();
    }

    /// <summary>The stuck phone gets a strike now and another a day later, which parks it.</summary>
    /// <returns>When it was parked.</returns>
    private async Task<DateTimeOffset> Park()
    {
        var first = await News();
        var parkedAt = await NewsAt(first + Day);
        Assert.Single(ParkedLines());
        return parkedAt;
    }

    private List<string> ParkedLines() =>
        _server.BatcherLogger.Entries.Where(e => e.Level == LogLevel.Information && e.Message.StartsWith("Finly parked", StringComparison.Ordinal)).Select(e => e.Message).ToList();

    private List<string> ThroughLines() =>
        _server.BatcherLogger.Entries.Where(e => e.Level == LogLevel.Information && e.Message.StartsWith("Finly got through", StringComparison.Ordinal)).Select(e => e.Message).ToList();

    private static List<string> Handles(SentRequest request) => request.Pairs.Select(p => p.Handle).ToList();

    /// <summary>Opens the blob a request carries for this handle: when it was sealed, and the titles it lists.</summary>
    private static (DateTimeOffset SealedAt, List<Guid> Titles) Opened(SentRequest request, string handle, KeyPair key)
    {
        var message = Opener.Open(request.Pairs.Single(p => p.Handle == handle).Blob, key.Private);
        var sealedAt = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(6, 4)));
        var titles = Enumerable.Range(0, message[10]).Select(i => new Guid(message.AsSpan(12 + (17 * i), 16), bigEndian: true)).ToList();
        return (sealedAt, titles);
    }

    /// <summary>Lets the run in flight go on, firing its waits, until the test's condition holds.</summary>
    private async Task Until(Func<bool> reached)
    {
        for (var turns = 0; !reached(); turns++)
        {
            Assert.True(turns < 5_000, "The run never got there.");
            if (!_server.Time.FireNext(t => t.IsWait))
            {
                await Task.Delay(1);
            }
        }
    }
}
