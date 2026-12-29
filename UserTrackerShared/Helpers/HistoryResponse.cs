using System.Net;

namespace UserTrackerShared.Helpers
{
    /// <summary>What a `/room-history` answer means for the caller.</summary>
    public enum HistoryOutcome
    {
        /// <summary>The file arrived.</summary>
        Data,

        /// <summary>There is no file for this room and window, and there never will be.</summary>
        Absent,

        /// <summary>The server says the file is not written yet. Asking again is the whole point.</summary>
        AskAgain,

        /// <summary>The read failed, or the server cannot say which of the above it is.</summary>
        Failed,
    }

    /// <summary>
    /// Reading a `/room-history` status code, on servers that can tell the cases apart and on
    /// servers that cannot.
    ///
    /// <para>
    /// Stock screepsmod-history has one answer for every failure: the backend turns any error from
    /// `onGetRoomHistory` into a bare 500, so a quiet room, a chunk that is not written yet, a
    /// trimmed one and a failing disk are indistinguishable. Everything here maps that to
    /// <see cref="HistoryOutcome.Failed"/>, which is the behaviour the tracker has always had, and
    /// most servers will never produce anything else. Nothing below changes what happens against
    /// one of them.
    /// </para>
    /// <para>
    /// A server whose history mod reports each case separately answers 404/410 for "nothing here,
    /// stop asking" and 425 for "not yet, ask again", and marks each response with an
    /// `X-History-Status` header naming the reason. That distinction is worth acting on: it is the
    /// difference between five wasted attempts on a room that went quiet and a window that is
    /// recovered instead of lost.
    /// </para>
    /// </summary>
    public static class HistoryResponse
    {
        /// <summary>The header a status-reporting server sets, naming the reason in words.</summary>
        public const string ReasonHeader = "X-History-Status";

        public static HistoryOutcome Classify(int statusCode)
        {
            if (statusCode >= 200 && statusCode <= 299) return HistoryOutcome.Data;

            switch (statusCode)
            {
                // Final, and only ever said by a server that can tell the difference: the window is
                // closed and this room produced nothing in it (404), what it produced has been
                // trimmed (410), or the request itself can never be satisfied (400) - a tick that
                // is not a multiple of the chunk size, say. Retrying any of these is waste, and
                // counting them as losses would bury the losses that are real.
                case 400:
                case 404:
                case 410:
                    return HistoryOutcome.Absent;

                // 425 Too Early: the ticks exist and the chunk has not been written yet. Per-room
                // and precise, so it is worth queueing on its own, without the "was this room
                // producing data a file ago?" guess that a 500 needs.
                case 425:
                    return HistoryOutcome.AskAgain;

                // Everything else, 500 included. On a stock server that is every absent room, which
                // is why this path keeps the existing live-rooms-only queueing rather than asking
                // again for all of them. 503 lands here deliberately too: a status-reporting server
                // sends it when it cannot read the world clock, which is a whole-server condition
                // that would otherwise queue every room at once.
                default:
                    return HistoryOutcome.Failed;
            }
        }

        public static HistoryOutcome Classify(HttpStatusCode statusCode) => Classify((int)statusCode);
    }
}
