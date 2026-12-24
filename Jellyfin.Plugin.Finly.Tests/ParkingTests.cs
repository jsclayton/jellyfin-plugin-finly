using Jellyfin.Plugin.Finly.Sending;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>
/// What holds a subscription back besides pacing (PROTOCOL.md § 12.5), on its own: strikes and parking, and the wait
/// a send that didn't go through leaves on the pending titles.
/// </summary>
public class ParkingTests
{
    private const string Handle = "handle";
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 20, 0, 0, TimeSpan.Zero);
    private static readonly SignInKey Phone = new(Guid.NewGuid(), "phone", 1);
    private static readonly SignInKey Other = new(Guid.NewGuid(), "someone else's", 7);

    /// <summary>The phone is sent, the relay gives someone else a real answer, and asks for the phone's push again.</summary>
    /// <returns>Whether that parked it.</returns>
    private static bool Strike(Parking parking, DateTimeOffset now, string handle = Handle)
    {
        parking.Sent(Phone, handle);
        parking.Answered(Other);
        return parking.Again(Phone, handle, now);
    }

    [Fact]
    public void StrikeADayAfterTheFirstParksAndOneJustShortDoesnt()
    {
        var parking = new Parking();
        Assert.False(Strike(parking, T0));
        Assert.False(Strike(parking, T0.AddHours(12)));
        Assert.False(Strike(parking, T0 + Parking.After - TimeSpan.FromTicks(1)));
        Assert.False(parking.IsParked(Phone));
        Assert.Equal(DateTimeOffset.MinValue, parking.NextTry(Phone, T0.AddHours(23)));

        Assert.True(Strike(parking, T0 + Parking.After));
        Assert.True(parking.IsParked(Phone));
    }

    [Fact]
    public void AgainWhileTheRelayAnswersNobodyElseIsNoStrike()
    {
        // Sent and asked for again for a week, and the relay gives nobody a real answer: the only subscription on a
        // server, or a relay that answers nobody.
        var parking = new Parking();
        for (var day = 0; day <= 7; day++)
        {
            parking.Sent(Phone, Handle);
            Assert.False(parking.Again(Phone, Handle, T0.AddDays(day)));
        }

        Assert.False(parking.IsParked(Phone));

        // The first real answer for someone else makes the next again its first strike, not one a week old.
        Assert.False(Strike(parking, T0.AddDays(8)));
        Assert.False(Strike(parking, T0.AddDays(8).AddHours(23)));
        Assert.True(Strike(parking, T0.AddDays(9)));
    }

    [Fact]
    public void AnswerForSomeoneElseCountsFromTheSendBeforeThisOne()
    {
        var parking = new Parking();

        // An answer older than the subscription's first send says nothing about it.
        parking.Answered(Other);
        parking.Sent(Phone, Handle);
        Assert.False(parking.Again(Phone, Handle, T0));
        parking.Sent(Phone, Handle);
        Assert.False(parking.Again(Phone, Handle, T0.AddDays(2)));

        // An answer that arrives after a send counts for that send: the first strike.
        parking.Sent(Phone, Handle);
        parking.Answered(Other);
        Assert.False(parking.Again(Phone, Handle, T0.AddDays(3)));

        // It came after that send, so it counts for the next one too: a strike, a day and more after the first.
        parking.Sent(Phone, Handle);
        Assert.True(parking.Again(Phone, Handle, T0.AddDays(5)));
    }

    [Fact]
    public void AnswerOlderThanThePreviousSendIsNoStrike()
    {
        var parking = new Parking();
        Assert.False(Strike(parking, T0));

        // The answer of the first send's time counts once more, at the next send, and that is not a day on.
        parking.Sent(Phone, Handle);
        Assert.False(parking.Again(Phone, Handle, T0.AddMinutes(1)));

        // From then on it is older than the previous send: no strike, however long after the first.
        for (var day = 1; day <= 3; day++)
        {
            parking.Sent(Phone, Handle);
            Assert.False(parking.Again(Phone, Handle, T0.AddDays(day)));
        }

        Assert.False(parking.IsParked(Phone));

        // A new answer for someone else, before the send or after it, is one.
        parking.Answered(Other);
        parking.Sent(Phone, Handle);
        Assert.True(parking.Again(Phone, Handle, T0.AddDays(4)));
    }

    [Fact]
    public void ParkedSubscriptionIsTriedADayAfterItsLastTry()
    {
        var parking = new Parking();
        Strike(parking, T0);
        var parkedAt = T0.AddDays(3);
        Assert.True(Strike(parking, parkedAt));
        Assert.Equal(parkedAt + Parking.Gap, parking.NextTry(Phone, parkedAt.AddHours(1)));

        // A strike for one that is parked parks nothing anew, and a try moves the next one a day on.
        Assert.False(Strike(parking, parkedAt + Parking.Gap));
        Assert.Equal(parkedAt + Parking.Gap, parking.NextTry(Phone, parkedAt + Parking.Gap));
        parking.Tried(Phone, parkedAt + Parking.Gap);
        Assert.Equal(parkedAt + Parking.Gap + Parking.Gap, parking.NextTry(Phone, parkedAt + Parking.Gap));
    }

    [Fact]
    public void ItsOwnRealAnswerClearsTheStrikesAndEndsTheParking()
    {
        var parking = new Parking();
        Strike(parking, T0);
        Assert.False(parking.Answered(Phone));

        // Its own answer is no strike against it: the again after it is nothing, and the strike after that is the
        // first again.
        parking.Sent(Phone, Handle);
        Assert.False(parking.Again(Phone, Handle, T0.AddDays(1)));
        Assert.False(Strike(parking, T0.AddDays(2)));
        Assert.False(Strike(parking, T0.AddDays(2).AddHours(23)));
        Assert.True(Strike(parking, T0.AddDays(3)));

        Assert.True(parking.Answered(Phone));
        Assert.False(parking.IsParked(Phone));
        Assert.Equal(DateTimeOffset.MinValue, parking.NextTry(Phone, T0.AddDays(3)));
        Assert.False(parking.Answered(Phone));
    }

    [Fact]
    public void NewHandleStartsClean()
    {
        var parking = new Parking();
        Strike(parking, T0);

        // A strike for a new handle is its first, whatever the old one had.
        Assert.False(Strike(parking, T0.AddDays(1), "another"));
        Assert.False(Strike(parking, T0.AddDays(1).AddHours(23), "another"));
        Assert.True(Strike(parking, T0.AddDays(2), "another"));

        // A parked subscription that registers a new handle is forgotten at the next look.
        parking.Forget(new Dictionary<SignInKey, string> { [Phone] = "a third" }, T0.AddDays(2));
        Assert.False(parking.IsParked(Phone));
    }

    [Fact]
    public void NewHandleDoesntRememberWhatTheRelayAnsweredBeforeIt()
    {
        var parking = new Parking();
        parking.Sent(Phone, Handle);
        parking.Answered(Other);

        // The answer came after the old handle's send. The new handle was never sent before: it is no strike.
        parking.Sent(Phone, "another");
        Assert.False(parking.Again(Phone, "another", T0));
        Assert.False(Strike(parking, T0.AddDays(2), "another"));
        Assert.False(Strike(parking, T0.AddDays(2).AddHours(23), "another"));
        Assert.True(Strike(parking, T0.AddDays(3), "another"));
    }

    [Fact]
    public void ForgetDropsEndedSignInsAndKeepsTheRest()
    {
        var parking = new Parking();
        var pad = new SignInKey(Phone.UserId, "pad", 2);
        Strike(parking, T0);
        parking.Sent(pad, "pad-handle");
        parking.Answered(Other);
        parking.Again(pad, "pad-handle", T0);

        parking.Forget(new Dictionary<SignInKey, string> { [Phone] = Handle }, T0.AddHours(1));

        Assert.True(Strike(parking, T0.AddDays(1)));
        parking.Sent(pad, "pad-handle");
        parking.Answered(Other);
        Assert.False(parking.Again(pad, "pad-handle", T0.AddDays(1)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(24 * 7)]
    public void ClockThatGoesBackParksNobodyEarly(int hours)
    {
        // A strike, then the clock goes back: the strike it recorded is in the future.
        var parking = new Parking();
        Strike(parking, T0.AddHours(hours));

        // However far apart the two times are, a strike now is not a day after the first.
        Assert.False(Strike(parking, T0));
        Assert.False(Strike(parking, T0 + Parking.After - TimeSpan.FromMinutes(1)));

        // The first strike counts from when the clock was first read after the change: a day on parks, not a day
        // after the old time.
        Assert.True(Strike(parking, T0 + Parking.After));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(24 * 7)]
    public void ClockThatGoesBackOrOnMakesNoStrikeAndHidesNone(int hours)
    {
        // What the relay answered someone else since the last send is counted, not timed.
        var parking = new Parking();
        Assert.False(Strike(parking, T0.AddHours(hours)));

        // The clock goes back. No answer for anyone else: no strike, whatever the two times say.
        parking.Sent(Phone, Handle);
        parking.Sent(Phone, Handle);
        Assert.False(parking.Again(Phone, Handle, T0));
        parking.Sent(Phone, Handle);
        Assert.False(parking.Again(Phone, Handle, T0.AddDays(30)));
        Assert.False(parking.IsParked(Phone));

        // The clock goes back again, and an answer for someone else arrives "before" the last send by the clock:
        // it is a strike all the same.
        parking.Sent(Phone, Handle);
        parking.Answered(Other);
        Assert.True(parking.Again(Phone, Handle, T0.AddDays(31)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(24 * 7)]
    public void ClockThatGoesBackHoldsAParkedOneAtMostADayEvenWhenAskedAgain(int hours)
    {
        // Parked, then the clock goes back: its last try is in the future.
        var parking = new Parking();
        Strike(parking, T0.AddHours(hours) - Parking.After);
        Assert.True(Strike(parking, T0.AddHours(hours)));
        var keep = new Dictionary<SignInKey, string> { [Phone] = Handle };

        // Asked at every look, the next try doesn't slide: it stays at most a day away.
        for (var hour = 0; hour <= 24; hour++)
        {
            var now = T0.AddHours(hour);
            parking.Forget(keep, now);
            Assert.Equal(T0 + Parking.Gap, parking.NextTry(Phone, now));
        }

        // A try then is followed by the next a day later, as any other.
        parking.Tried(Phone, T0 + Parking.Gap);
        Assert.Equal(T0 + Parking.Gap + Parking.Gap, parking.NextTry(Phone, T0 + Parking.Gap));
    }

    [Fact]
    public void WaitASendLeftEndsWhenItIsOverOrReleased()
    {
        var pending = new PendingTitles();
        Assert.Equal(DateTimeOffset.MinValue, pending.NotBefore(T0));

        pending.Hold(T0, TimeSpan.FromSeconds(60));
        Assert.Equal(T0.AddSeconds(60), pending.NotBefore(T0));
        Assert.Equal(T0.AddSeconds(60), pending.NotBefore(T0.AddHours(1)));

        pending.Release();
        Assert.Equal(DateTimeOffset.MinValue, pending.NotBefore(T0));

        // A wait of nothing, or less, is no wait.
        pending.Hold(T0, TimeSpan.FromSeconds(-5));
        Assert.Equal(DateTimeOffset.MinValue, pending.NotBefore(T0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    public void ClockThatGoesBackHoldsTheTitlesAtMostTheirWait(int hours)
    {
        var pending = new PendingTitles();
        pending.Hold(T0.AddHours(hours), Pacing.Gap);

        Assert.Equal(T0 + Pacing.Gap, pending.NotBefore(T0));
        Assert.Equal(T0 + Pacing.Gap, pending.NotBefore(T0.AddMinutes(10)));
        Assert.Equal(T0 + Pacing.Gap, pending.NotBefore(T0 + Pacing.Gap));
    }
}
