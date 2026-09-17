using System.Collections.Concurrent;

namespace UserTrackerShared.Helpers
{
    /// <summary>
    /// Asks rooms that just answered nothing a little less often, without letting any room go blind
    /// for long.
    ///
    /// <para>
    /// `/room-history` answers HTTP 500 with an empty body when a room has no file for the window
    /// being asked about. Measured on a private server: 484 rooms asked per cycle, about 50 able to
    /// answer, 2042 of 2178 requests returning that 500. Each miss still costs a request and one of
    /// the bounded API slots, so the cycle was spent mostly on rooms that had nothing to give, and
    /// the sync trailed the server by roughly a thousand ticks.
    /// </para>
    /// <para>
    /// A room is not permanently empty, which is what shapes this. Measured on the same server: 275
    /// distinct rooms produced history over a recent span while only about 50 had a file in any
    /// given window. Empty is a property of a room *and a window*, not of a room. A colony starting
    /// to mine a remote is that same fact from the other side: a room that answered nothing for
    /// hours suddenly has files. So the backoff is short and hard-capped at
    /// <see cref="MaxBackoffTicks"/> - ten windows - rather than clever. Anything longer trades away
    /// data that is not ours to trade.
    /// </para>
    /// <para>
    /// Misses only count when something else in the same cycle succeeded. A server that is down,
    /// restarting or unreachable misses every room at once, which says nothing about any of them;
    /// without that rule one outage would sleep the whole map.
    /// </para>
    /// </summary>
    public class RoomHistoryCooldown
    {
        /// <summary>Two windows after a first miss: the cheapest useful saving.</summary>
        public const long FirstBackoffTicks = 200;

        /// <summary>
        /// Ten windows, and never more. A room that starts producing history - a new remote, an
        /// invader, a claim - is picked up within this, so the worst case is bounded and small
        /// rather than depending on where the room is or who is near it.
        /// </summary>
        public const long MaxBackoffTicks = 1000;

        private sealed class RoomState
        {
            public int ConsecutiveMisses;
            public long RetryAtTick;
        }

        private readonly ConcurrentDictionary<string, RoomState> _sleeping = new();
        private readonly ConcurrentQueue<(string Room, long Tick)> _pendingMisses = new();

        /// <summary>Rooms currently being skipped, so a shrinking room list is visible.</summary>
        public int SleepingRooms => _sleeping.Count;

        /// <summary>True when this room should be asked for history at this tick.</summary>
        public bool ShouldFetch(string room, long tick)
        {
            return !_sleeping.TryGetValue(room, out var state) || tick >= state.RetryAtTick;
        }

        /// <summary>
        /// Records what a fetch returned. Successes take effect immediately; misses wait for
        /// <see cref="EndCycle"/> to say whether the server was answering anyone at all.
        /// </summary>
        public void Record(string room, long tick, int statusCode)
        {
            if (statusCode == 200)
            {
                _sleeping.TryRemove(room, out _);
                return;
            }

            _pendingMisses.Enqueue((room, tick));
        }

        /// <summary>
        /// Closes a cycle. <paramref name="anySuccess"/> is the evidence that the server was
        /// reachable: without it, this cycle's misses are discarded rather than believed.
        /// </summary>
        public void EndCycle(bool anySuccess)
        {
            while (_pendingMisses.TryDequeue(out var miss))
            {
                if (!anySuccess) continue;

                var state = _sleeping.GetOrAdd(miss.Room, _ => new RoomState());
                lock (state)
                {
                    // Capped before shifting: 200 << 31 overflows into nonsense, and a room that
                    // missed 30 times is no more absent than one that missed 5.
                    state.ConsecutiveMisses = Math.Min(state.ConsecutiveMisses + 1, 16);
                    var backoff = FirstBackoffTicks << (state.ConsecutiveMisses - 1);
                    if (backoff <= 0 || backoff > MaxBackoffTicks) backoff = MaxBackoffTicks;
                    state.RetryAtTick = miss.Tick + backoff;
                }
            }
        }
    }
}
