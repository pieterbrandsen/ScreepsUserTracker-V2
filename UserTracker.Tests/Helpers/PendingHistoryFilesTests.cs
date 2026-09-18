using System.Linq;
using UserTrackerShared.Helpers;
using Xunit;

namespace UserTracker.Tests.Helpers
{
    public class PendingHistoryFilesTests
    {
        private const long TicksInFile = 100;

        [Fact]
        public void ARoomThatNeverHadDataIsNotQueued()
        {
            // Most rooms on a server hold nothing and answer 500 forever. Retrying those is the
            // cost the plain-500 rule was introduced to remove.
            var pending = new PendingHistoryFiles();
            Assert.False(pending.Missed("W40N40", 1000, TicksInFile));
            Assert.Equal(0, pending.Count);
        }

        [Fact]
        public void ARoomThatHadDataInThePreviousFileIsQueued()
        {
            // The case that lost twenty windows of a benchmark: W7N3 was producing data, one file
            // came back empty, and the cursor moved on.
            var pending = new PendingHistoryFiles();
            pending.Succeeded("W7N3", 24300);
            Assert.True(pending.Missed("W7N3", 24400, TicksInFile));
            Assert.Equal(1, pending.Count);
        }

        [Fact]
        public void ARoomThatWentQuietLongAgoIsNotQueuedForever()
        {
            var pending = new PendingHistoryFiles();
            pending.Succeeded("W7N3", 1000);
            Assert.False(pending.Missed("W7N3", 5000, TicksInFile), "five thousand ticks later is not a blip");
        }

        [Fact]
        public void AFileThatArrivesLaterStopsBeingPending()
        {
            var pending = new PendingHistoryFiles();
            pending.Succeeded("W7N3", 24300);
            pending.Missed("W7N3", 24400, TicksInFile);

            pending.Succeeded("W7N3", 24400);

            Assert.Equal(0, pending.Count);
            Assert.Empty(pending.Due(25000));
        }

        [Fact]
        public void OnlyFilesOlderThanTheOneBeingReadAreDue()
        {
            var pending = new PendingHistoryFiles();
            pending.Succeeded("W7N3", 24300);
            pending.Missed("W7N3", 24400, TicksInFile);
            pending.Succeeded("W7N3", 24500);
            pending.Missed("W7N3", 24600, TicksInFile);

            var due = pending.Due(24600);

            Assert.Single(due);
            Assert.Equal(24400, due[0].File);
        }

        [Fact]
        public void TheOldestFilesComeFirstAndTheCycleIsBounded()
        {
            var pending = new PendingHistoryFiles(maxAttempts: 5, maxPerCycle: 2);
            foreach (var file in new long[] { 2000, 1000, 3000 })
            {
                pending.Succeeded("W7N3", file - TicksInFile);
                pending.Missed("W7N3", file, TicksInFile);
            }

            var due = pending.Due(9000);

            Assert.Equal(2, due.Count);
            Assert.Equal(new long[] { 1000, 2000 }, due.Select(d => d.File).ToArray());
        }

        [Fact]
        public void AFileIsGivenUpOnAfterTheLastAttempt()
        {
            // A file the server will never write - the window a teardown killed - must stop costing
            // a request every cycle, and the caller is told so it can be said out loud.
            var pending = new PendingHistoryFiles(maxAttempts: 3);
            pending.Succeeded("W7N3", 24800);
            pending.Missed("W7N3", 24900, TicksInFile);

            Assert.True(pending.Attempted("W7N3", 24900));
            Assert.True(pending.Attempted("W7N3", 24900));
            Assert.False(pending.Attempted("W7N3", 24900), "the third attempt is the last one");
            Assert.Equal(0, pending.Count);
            Assert.Empty(pending.Due(25000));
        }

        [Fact]
        public void ClearForgetsAWorldThatRestarted()
        {
            var pending = new PendingHistoryFiles();
            pending.Succeeded("W7N3", 24300);
            pending.Missed("W7N3", 24400, TicksInFile);

            pending.Clear();

            Assert.Equal(0, pending.Count);
            Assert.False(pending.Missed("W7N3", 24400, TicksInFile), "the new world has no history with us");
        }
    }
}
