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
    public void SkipsARoomThatHasNoHistory_UntilItsBackoffExpires()
    {
        var cooldown = new RoomHistoryCooldown();

        cooldown.Record("W40N40", 1000, 500);
        cooldown.Record("W7N3", 1000, 200);
        cooldown.EndCycle(anySuccess: true);

        Assert.False(cooldown.ShouldFetch("W40N40", 1100));
        Assert.False(cooldown.ShouldFetch("W40N40", 1000 + RoomHistoryCooldown.FirstBackoffTicks - 1));
        // Re-probed once the backoff is up: a room gains history the moment somebody claims it.
        Assert.True(cooldown.ShouldFetch("W40N40", 1000 + RoomHistoryCooldown.FirstBackoffTicks));
        // A room that answered is never skipped.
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
        // Second miss waits twice as long as the first.
        Assert.False(cooldown.ShouldFetch("W40N40", RoomHistoryCooldown.FirstBackoffTicks * 2));
        Assert.True(cooldown.ShouldFetch("W40N40", RoomHistoryCooldown.FirstBackoffTicks * 3));

        for (var i = 0; i < 40; i++)
        {
            cooldown.Record("W40N40", 100_000, 500);
            cooldown.EndCycle(anySuccess: true);
        }

        // However many times it misses, it is asked again within the ceiling rather than dropped.
        Assert.False(cooldown.ShouldFetch("W40N40", 100_000 + RoomHistoryCooldown.MaxBackoffTicks - 1));
        Assert.True(cooldown.ShouldFetch("W40N40", 100_000 + RoomHistoryCooldown.MaxBackoffTicks));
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
    public void ACycleWhereNothingSucceededPutsNoRoomToSleep()
    {
        // A server that is down, restarting or unreachable makes every room miss at once. That says
        // nothing about any individual room, and believing it would sleep the whole map on one
        // outage - the exact failure this class exists to prevent, inverted.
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

        // The next cycle reaches the server and W40N40 answers: nothing from the outage lingers.
        cooldown.Record("W40N40", 5100, 200);
        cooldown.EndCycle(anySuccess: true);

        Assert.Equal(0, cooldown.SleepingRooms);
        Assert.True(cooldown.ShouldFetch("W40N40", 5100));
    }
}
