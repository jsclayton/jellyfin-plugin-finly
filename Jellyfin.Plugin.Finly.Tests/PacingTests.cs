using Jellyfin.Plugin.Finly.Sending;

namespace Jellyfin.Plugin.Finly.Tests;

/// <summary>The quiet wait (PROTOCOL.md § 12.3) and the pushes-per-hour limit (§ 12.5), on their own.</summary>
public class PacingTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 20, 0, 0, TimeSpan.Zero);
    private static readonly SignInKey Phone = new(Guid.NewGuid(), "phone", 1);

    [Fact]
    public void BurstKeepsEachIdOnceInTheOrderFirstAdded()
    {
        var burst = new Burst();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        burst.Add(a, T0);
        burst.Add(b, T0.AddSeconds(1));
        burst.Add(a, T0.AddSeconds(2));

        Assert.Null(burst.TakeIfEnded(T0.AddSeconds(2) + Burst.QuietWait - TimeSpan.FromTicks(1)));
        var items = burst.TakeIfEnded(T0.AddSeconds(2) + Burst.QuietWait);

        Assert.Equal(new[] { new HeardItem(a, T0), new HeardItem(b, T0.AddSeconds(1)) }, items);
        Assert.Null(burst.EndsAt);
        Assert.Null(burst.TakeIfEnded(T0.AddDays(1)));
    }

    [Fact]
    public void ClockThatGoesBackDoesntStretchABurst()
    {
        var burst = new Burst();
        burst.Add(Guid.NewGuid(), T0);
        burst.Add(Guid.NewGuid(), T0.AddHours(-1));
        Assert.Equal(T0 + Burst.QuietWait, burst.EndsAt);
    }

    [Fact]
    public void FirstPushGoesAtOnce()
    {
        Assert.Equal(T0, new Pacing().NextSlot(Phone, T0));
    }

    [Fact]
    public void PushesAreTwentyMinutesApartAndTwoAnHour()
    {
        var pacing = new Pacing();
        pacing.Count(Phone, T0);
        Assert.Equal(T0.AddMinutes(20), pacing.NextSlot(Phone, T0.AddMinutes(1)));

        pacing.Count(Phone, T0.AddMinutes(30));
        Assert.Equal(T0.AddMinutes(60), pacing.NextSlot(Phone, T0.AddMinutes(31)));

        // At 60 the first push leaves the window: one in the last hour, 30 minutes ago.
        Assert.Equal(T0.AddMinutes(60), pacing.NextSlot(Phone, T0.AddMinutes(60)));
        pacing.Count(Phone, T0.AddMinutes(60));
        Assert.Equal(T0.AddMinutes(90), pacing.NextSlot(Phone, T0.AddMinutes(61)));
    }

    [Fact]
    public void ClockThatGoesBackHoldsAtMostAnHour()
    {
        var pacing = new Pacing();
        pacing.Count(Phone, T0.AddDays(1));
        pacing.Count(Phone, T0.AddDays(1).AddMinutes(30));
        Assert.Equal(T0.AddMinutes(60), pacing.NextSlot(Phone, T0));
    }

    [Fact]
    public void ClockThatGoesBackADayHoldsAtMostAnHourEvenWhenAskedAgain()
    {
        // Two pushes, then the clock goes back a day. The pushes it recorded are in the future.
        var pacing = new Pacing();
        pacing.Count(Phone, T0.AddDays(1));
        pacing.Count(Phone, T0.AddDays(1).AddMinutes(30));
        var keep = new HashSet<SignInKey> { Phone };

        // Asked at every look, as the batcher asks, the slot doesn't slide: it stays at most an hour away.
        for (var minutes = 0; minutes <= 60; minutes += 5)
        {
            var now = T0.AddMinutes(minutes);
            pacing.Forget(keep, now);
            Assert.True(pacing.NextSlot(Phone, now) <= T0.AddMinutes(60));
        }

        Assert.Equal(T0.AddMinutes(60), pacing.NextSlot(Phone, T0.AddMinutes(60)));

        // A push at that slot is paced from there, as any other.
        pacing.Count(Phone, T0.AddMinutes(60));
        Assert.Equal(T0.AddMinutes(80), pacing.NextSlot(Phone, T0.AddMinutes(61)));
    }

    [Fact]
    public void ClockThatGoesBackHoldsAtMostAnHourWithoutForget()
    {
        var pacing = new Pacing();
        pacing.Count(Phone, T0.AddDays(1));
        pacing.Count(Phone, T0.AddDays(1).AddMinutes(30));

        Assert.Equal(T0.AddMinutes(60), pacing.NextSlot(Phone, T0));
        Assert.Equal(T0.AddMinutes(60), pacing.NextSlot(Phone, T0.AddMinutes(30)));
        Assert.Equal(T0.AddMinutes(60), pacing.NextSlot(Phone, T0.AddMinutes(60)));
    }

    [Fact]
    public void ForgetDropsOldPushesAndEndedSignIns()
    {
        var pacing = new Pacing();
        var pad = new SignInKey(Phone.UserId, "pad", 2);
        pacing.Count(Phone, T0);
        pacing.Count(pad, T0);

        pacing.Forget(new HashSet<SignInKey> { Phone }, T0.AddMinutes(1));
        Assert.Equal(T0.AddMinutes(20), pacing.NextSlot(Phone, T0.AddMinutes(1)));
        Assert.Equal(T0.AddMinutes(1), pacing.NextSlot(pad, T0.AddMinutes(1)));

        pacing.Forget(new HashSet<SignInKey> { Phone }, T0.AddMinutes(60));
        Assert.Equal(T0.AddMinutes(60), pacing.NextSlot(Phone, T0.AddMinutes(60)));
    }
}
