using UserTrackerShared.Helpers;

namespace UserTracker.Tests.Helpers
{
    public class ObservedTickTimesTests
    {
        [Fact]
        public void At_WithoutAnyTickSeen_IsUnknown() => Assert.Null(new ObservedTickTimes().At(100));

        [Fact]
        public void At_SpreadsTicksBetweenTheTimesTheServerWasAsked()
        {
            var clock = new ObservedTickTimes();
            clock.Observe(100, 10_000);
            clock.Observe(200, 20_000);
            clock.Observe(400, 30_000);
            Assert.Equal(15_000, clock.At(150));
            Assert.Equal(25_000, clock.At(300));
            Assert.Equal(30_000, clock.At(500));
        }

        [Fact]
        public void At_CountsBackBeforeTheFirstTickSeen()
        {
            var clock = new ObservedTickTimes();
            clock.Observe(1000, 100_000);
            Assert.Equal(100_000, clock.At(500));
            clock.Observe(1100, 110_000);
            Assert.Equal(50_000, clock.At(500));
        }

        [Fact]
        public void Observe_AfterAReset_ForgetsTheOldWorld()
        {
            var clock = new ObservedTickTimes();
            clock.Observe(1000, 100_000);
            clock.Observe(1100, 110_000);
            clock.Observe(10, 120_000);
            Assert.Equal(120_000, clock.At(10));
        }
    }
}
