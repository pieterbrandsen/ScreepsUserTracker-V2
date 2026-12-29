using System.Net;
using UserTrackerShared.Helpers;
using Xunit;

namespace UserTracker.Tests.Helpers
{
    public class HistoryResponseTests
    {
        [Fact]
        public void AStockServerIsUnaffected()
        {
            // The important case: most servers run screepsmod-history unmodified, where the backend
            // turns every failure into one 500. That has to keep meaning what it has always meant
            // here - "probably nothing, queue it only if this room was live" - or every empty room
            // on every such server goes back to being retried.
            Assert.Equal(HistoryOutcome.Failed, HistoryResponse.Classify(500));
            Assert.Equal(HistoryOutcome.Data, HistoryResponse.Classify(200));
        }

        [Fact]
        public void AServerThatCanSayNothingIsHereIsBelieved()
        {
            Assert.Equal(HistoryOutcome.Absent, HistoryResponse.Classify(404));
            Assert.Equal(HistoryOutcome.Absent, HistoryResponse.Classify(410));
            Assert.Equal(HistoryOutcome.Absent, HistoryResponse.Classify(400));
        }

        [Fact]
        public void AServerThatSaysNotYetIsAskedAgain()
        {
            Assert.Equal(HistoryOutcome.AskAgain, HistoryResponse.Classify(425));
        }

        [Fact]
        public void AWholeServerConditionDoesNotQueueEveryRoom()
        {
            // 503 is "the world clock could not be read", which is true of every room at once.
            // Queueing them all unconditionally would be worse than the existing rule, so it stays
            // on the live-rooms path with 500.
            Assert.Equal(HistoryOutcome.Failed, HistoryResponse.Classify(503));
            Assert.Equal(HistoryOutcome.Failed, HistoryResponse.Classify(502));
            Assert.Equal(HistoryOutcome.Failed, HistoryResponse.Classify(504));
            Assert.Equal(HistoryOutcome.Failed, HistoryResponse.Classify(429));
        }

        [Fact]
        public void TheHttpStatusCodeOverloadAgrees()
        {
            Assert.Equal(HistoryOutcome.Data, HistoryResponse.Classify(HttpStatusCode.OK));
            Assert.Equal(HistoryOutcome.Absent, HistoryResponse.Classify(HttpStatusCode.NotFound));
            Assert.Equal(HistoryOutcome.Failed, HistoryResponse.Classify(HttpStatusCode.InternalServerError));
        }

        [Fact]
        public void APendingFileTheServerLaterCallsAbsentIsForgottenWithoutBeingALoss()
        {
            var pending = new PendingHistoryFiles();
            pending.Succeeded("W7N3", 24300);
            Assert.True(pending.Missed("W7N3", 24400, 100));

            pending.Dropped("W7N3", 24400);
            Assert.Equal(0, pending.Count);
        }

        [Fact]
        public void ANotYetAnswerQueuesARoomThatWasNeverLive()
        {
            // A remote that starts producing history inside a window is exactly the case the
            // live-rooms filter cannot see, and the one M3 is judged on.
            var pending = new PendingHistoryFiles();
            Assert.False(pending.Missed("W7N3", 24400, 100), "no history yet, so the guess says no");
            Assert.True(pending.Queue("W7N3", 24400), "but the server said the file is coming");
            Assert.Equal(1, pending.Count);
        }
    }
}
