using UserTrackerShared.Helpers;
using Xunit;

namespace UserTracker.Tests.Helpers;

public class SubFileTimestampsTests
{
    private const long FileTs = 1_789_662_663_563;

    [Fact]
    public void SpreadsWindowsAcrossTheGapToThePreviousFile()
    {
        // 100 ticks took 20s, so each 10-tick window took 2s.
        var previous = FileTs - 20_000;

        Assert.Equal(FileTs - 18_000, SubFileTimestamps.ForWindow(FileTs, previous, 0, 10));
        Assert.Equal(FileTs - 10_000, SubFileTimestamps.ForWindow(FileTs, previous, 4, 10));
        Assert.Equal(FileTs - 2_000, SubFileTimestamps.ForWindow(FileTs, previous, 8, 10));
    }

    [Fact]
    public void TheLastWindowKeepsTheFileTimestamp()
    {
        // So a series still ends where its file says, and 100/100 is untouched.
        var previous = FileTs - 20_000;

        Assert.Equal(FileTs, SubFileTimestamps.ForWindow(FileTs, previous, 9, 10));
        Assert.Equal(FileTs, SubFileTimestamps.ForWindow(FileTs, previous, 0, 1));
    }

    [Fact]
    public void EveryWindowGetsADistinctTimestamp()
    {
        var previous = FileTs - 20_000;
        var stamps = new HashSet<long>();

        for (var i = 0; i < 10; i++)
        {
            stamps.Add(SubFileTimestamps.ForWindow(FileTs, previous, i, 10));
        }

        // The whole point: ten observations, ten points in time.
        Assert.Equal(10, stamps.Count);
    }

    [Fact]
    public void KeepsOrderWithinTheFile()
    {
        var previous = FileTs - 20_000;
        long last = 0;

        for (var i = 0; i < 10; i++)
        {
            var stamp = SubFileTimestamps.ForWindow(FileTs, previous, i, 10);
            Assert.True(stamp > last);
            last = stamp;
        }
    }

    [Theory]
    [InlineData(0)]                 // no previous file: the first one of a run
    [InlineData(FileTs + 5_000)]    // previous is later: clocks moved or rows arrived out of order
    [InlineData(FileTs)]            // no gap at all
    public void FallsBackToTheFileTimestampWhenTheGapSaysNothing(long previous)
    {
        Assert.Equal(FileTs, SubFileTimestamps.ForWindow(FileTs, previous, 0, 10));
    }

    [Fact]
    public void RefusesToSpreadAcrossAGapThatIsNotATickRate()
    {
        // A restart, a replay or a paused world. Spreading here would invent timestamps for windows
        // that never ran, which is worse than stacking them honestly on one instant.
        var previous = FileTs - SubFileTimestamps.MaxPlausibleFileGapMillis - 1;

        Assert.Equal(FileTs, SubFileTimestamps.ForWindow(FileTs, previous, 0, 10));
    }

    [Fact]
    public void HandlesAWindowIndexOutsideTheFile()
    {
        var previous = FileTs - 20_000;

        Assert.Equal(FileTs, SubFileTimestamps.ForWindow(FileTs, previous, -1, 10));
        Assert.Equal(FileTs, SubFileTimestamps.ForWindow(FileTs, previous, 99, 10));
    }
}
