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

    [Fact]
    public void StrikeADayAfterTheFirstParksAndOneJustShortDoesnt()
    {
        var parking = new Parking();
        Assert.False(parking.Strike(Phone, Handle, T0));
        Assert.False(parking.Strike(Phone, Handle, T0.AddHours(12)));
        Assert.False(parking.Strike(Phone, Handle, T0 + Parking.After - TimeSpan.FromTicks(1)));
        Assert.False(parking.IsParked(Phone));
        Assert.Equal(DateTimeOffset.MinValue, parking.NextTry(Phone, T0.AddHours(23)));

        Assert.True(parking.Strike(Phone, Handle, T0 + Parking.After));
        Assert.True(parking.IsParked(Phone));
    }

    [Fact]
    public void ParkedSubscriptionIsTriedADayAfterItsLastTry()
    {
        var parking = new Parking();
        parking.Strike(Phone, Handle, T0);
        var parkedAt = T0.AddDays(3);
        Assert.True(parking.Strike(Phone, Handle, parkedAt));
        Assert.Equal(parkedAt + Parking.Gap, parking.NextTry(Phone, parkedAt.AddHours(1)));

        // A strike for one that is parked parks nothing anew, and a try moves the next one a day on.
        Assert.False(parking.Strike(Phone, Handle, parkedAt + Parking.Gap));
        Assert.Equal(parkedAt + Parking.Gap, parking.NextTry(Phone, parkedAt + Parking.Gap));
        parking.Tried(Phone, parkedAt + Parking.Gap);
        Assert.Equal(parkedAt + Parking.Gap + Parking.Gap, parking.NextTry(Phone, parkedAt + Parking.Gap));
    }

    [Fact]
    public void RealAnswerClearsTheStrikesAndEndsTheParking()
    {
        var parking = new Parking();
        parking.Strike(Phone, Handle, T0);
        Assert.False(parking.Clear(Phone));

        // The strike after it is the first again.
        Assert.False(parking.Strike(Phone, Handle, T0.AddDays(1)));
        Assert.True(parking.Strike(Phone, Handle, T0.AddDays(2)));
        Assert.True(parking.Clear(Phone));
        Assert.False(parking.IsParked(Phone));
        Assert.Equal(DateTimeOffset.MinValue, parking.NextTry(Phone, T0.AddDays(2)));
        Assert.False(parking.Clear(Phone));
    }

    [Fact]
    public void NewHandleStartsClean()
    {
        var parking = new Parking();
        parking.Strike(Phone, Handle, T0);

        // A strike for a new handle is its first, whatever the old one had.
        Assert.False(parking.Strike(Phone, "another", T0.AddDays(1)));
        Assert.False(parking.Strike(Phone, "another", T0.AddDays(1).AddHours(23)));
        Assert.True(parking.Strike(Phone, "another", T0.AddDays(2)));

        // A parked subscription that registers a new handle is forgotten at the next look.
        parking.Forget(new Dictionary<SignInKey, string> { [Phone] = "a third" }, T0.AddDays(2));
        Assert.False(parking.IsParked(Phone));
    }

    [Fact]
    public void ForgetDropsEndedSignInsAndKeepsTheRest()
    {
        var parking = new Parking();
        var pad = new SignInKey(Phone.UserId, "pad", 2);
        parking.Strike(Phone, Handle, T0);
        parking.Strike(pad, "pad-handle", T0);

        parking.Forget(new Dictionary<SignInKey, string> { [Phone] = Handle }, T0.AddHours(1));

        Assert.True(parking.Strike(Phone, Handle, T0.AddDays(1)));
        Assert.False(parking.Strike(pad, "pad-handle", T0.AddDays(1)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(24 * 7)]
    public void ClockThatGoesBackParksNobodyEarly(int hours)
    {
        // A strike, then the clock goes back: the strike it recorded is in the future.
        var parking = new Parking();
        parking.Strike(Phone, Handle, T0.AddHours(hours));

        // However far apart the two times are, a strike now is not a day after the first.
        Assert.False(parking.Strike(Phone, Handle, T0));
        Assert.False(parking.Strike(Phone, Handle, T0 + Parking.After - TimeSpan.FromMinutes(1)));

        // The first strike counts from when the clock was first read after the change: a day on parks, not a day
        // after the old time.
        Assert.True(parking.Strike(Phone, Handle, T0 + Parking.After));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(24 * 7)]
    public void ClockThatGoesBackHoldsAParkedOneAtMostADayEvenWhenAskedAgain(int hours)
    {
        // Parked, then the clock goes back: its last try is in the future.
        var parking = new Parking();
        parking.Strike(Phone, Handle, T0.AddHours(hours) - Parking.After);
        Assert.True(parking.Strike(Phone, Handle, T0.AddHours(hours)));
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
