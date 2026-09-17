using UserTrackerShared.Helpers;
using Xunit;

namespace UserTracker.Tests.Helpers;

public class RoomHistoryCooldownTests
{
    [Fact]
    public void FetchesEveryRoomBeforeAnythingIsKnown()
    {
        var cooldown = new RoomHistoryCooldown();

        Assert.True(cooldown.ShouldFetch("W1N1", 0));
        Assert.Equal(0, cooldown.SleepingRooms);
    }

    [Fact]
    public void SkipsARoomThatAnsweredNothing_UntilItsBackoffExpires()
    {
        var cooldown = new RoomHistoryCooldown();

        cooldown.Record("W40N40", 1000, 500);
        cooldown.Record("W7N3", 1000, 200);
        cooldown.EndCycle(anySuccess: true);

        Assert.False(cooldown.ShouldFetch("W40N40", 1000 + RoomHistoryCooldown.FirstBackoffTicks - 1));
        Assert.True(cooldown.ShouldFetch("W40N40", 1000 + RoomHistoryCooldown.FirstBackoffTicks));
        Assert.True(cooldown.ShouldFetch("W7N3", 1100));
    }

    [Fact]
    public void BacksOffFurtherOnRepeatedMisses_AndStopsAtTheCeiling()
    {
        var cooldown = new RoomHistoryCooldown();

        cooldown.Record("W40N40", 0, 500);
        cooldown.EndCycle(anySuccess: true);
        Assert.True(cooldown.ShouldFetch("W40N40", RoomHistoryCooldown.FirstBackoffTicks));

        cooldown.Record("W40N40", RoomHistoryCooldown.FirstBackoffTicks, 500);
        cooldown.EndCycle(anySuccess: true);
        Assert.False(cooldown.ShouldFetch("W40N40", RoomHistoryCooldown.FirstBackoffTicks * 2));
        Assert.True(cooldown.ShouldFetch("W40N40", RoomHistoryCooldown.FirstBackoffTicks * 3));
    }

    [Fact]
    public void NeverSleepsARoomForLongerThanTheCeiling()
    {
        // The property that keeps this safe: a room that starts producing history - a new remote,
        // an invader, a claim - is picked up within ten windows however long it was quiet before.
        var cooldown = new RoomHistoryCooldown();

        long tick = 0;
        for (var i = 0; i < 40; i++)
        {
            cooldown.Record("W40N40", tick, 500);
            cooldown.EndCycle(anySuccess: true);
            tick += RoomHistoryCooldown.MaxBackoffTicks;
        }

        Assert.False(cooldown.ShouldFetch("W40N40", tick - 1));
        Assert.True(cooldown.ShouldFetch("W40N40", tick));
    }

    [Fact]
    public void OneSuccessClearsARoomThatHadBeenSleeping()
    {
        var cooldown = new RoomHistoryCooldown();

        cooldown.Record("W40N40", 0, 500);
        cooldown.EndCycle(anySuccess: true);
        Assert.Equal(1, cooldown.SleepingRooms);

        cooldown.Record("W40N40", RoomHistoryCooldown.FirstBackoffTicks, 200);

        Assert.Equal(0, cooldown.SleepingRooms);
        Assert.True(cooldown.ShouldFetch("W40N40", RoomHistoryCooldown.FirstBackoffTicks));
    }

    [Fact]
    public void AnIntermittentRoomIsBackToTheShortestStepAfterOneAnswer()
    {
        // Rooms are live per window, not permanently: 275 rooms produced history over a recent span
        // while only about 50 had a file in any given window. One answer must undo the streak, or a
        // room busy every few windows would decay into being polled rarely.
        var cooldown = new RoomHistoryCooldown();

        for (var i = 0; i < 5; i++)
        {
            cooldown.Record("W20N20", i * RoomHistoryCooldown.MaxBackoffTicks, 500);
            cooldown.EndCycle(anySuccess: true);
        }

        cooldown.Record("W20N20", 50_000, 200);
        cooldown.Record("W20N20", 50_100, 500);
        cooldown.EndCycle(anySuccess: true);

        Assert.True(cooldown.ShouldFetch("W20N20", 50_100 + RoomHistoryCooldown.FirstBackoffTicks));
    }

    [Fact]
    public void ACycleWhereNothingSucceededPutsNoRoomToSleep()
    {
        // A server that is down or restarting misses every room at once. That says nothing about
        // any individual room, and believing it would sleep the whole map on one outage.
        var cooldown = new RoomHistoryCooldown();

        cooldown.Record("W7N3", 5000, 500);
        cooldown.Record("W5N8", 5000, 500);
        cooldown.EndCycle(anySuccess: false);

        Assert.Equal(0, cooldown.SleepingRooms);
        Assert.True(cooldown.ShouldFetch("W7N3", 5000));
        Assert.True(cooldown.ShouldFetch("W5N8", 5000));
    }

    [Fact]
    public void MissesFromAFailedCycleAreNotHeldAgainstTheNextOne()
    {
        var cooldown = new RoomHistoryCooldown();

        cooldown.Record("W40N40", 5000, 500);
        cooldown.EndCycle(anySuccess: false);

        cooldown.Record("W40N40", 5100, 200);
        cooldown.EndCycle(anySuccess: true);

        Assert.Equal(0, cooldown.SleepingRooms);
        Assert.True(cooldown.ShouldFetch("W40N40", 5100));
    }
}
