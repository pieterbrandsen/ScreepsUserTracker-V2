using System.Collections.Concurrent;

namespace UserTrackerShared.Helpers
{
    /// <summary>
    /// Keeps a shard sync from asking for history that does not exist.
    ///
    /// <para>
    /// `/room-history` answers HTTP 500 with an empty body for a room that has no file, and most
    /// rooms on a map never will have one. Measured on a private server: 2042 of 2178 requests in a
    /// cycle were that answer, 484 rooms were asked and about 50 could reply. Every one of those
    /// misses still costs a request and one of the API's bounded slots, so a cycle is spent almost
    /// entirely on rooms that cannot return anything, and the sync falls behind the server it is
    /// meant to be following.
    /// </para>
    /// <para>
    /// A room that misses is therefore skipped for a while - doubling from
    /// <see cref="FirstBackoffTicks"/> up to <see cref="MaxBackoffTicks"/> - and asked again after
    /// that. The backoff is capped rather than permanent because a room gains history the moment
    /// somebody claims it, and a tracker that stopped asking would never notice. One success clears
    /// the room entirely.
    /// </para>
    /// <para>
    /// Misses only count when something else in the same cycle succeeded. A server that is down,
    /// restarting or unreachable makes every room miss at once, and that says nothing about any
    /// individual room; without this rule a single outage would put the whole map to sleep for the
    /// maximum backoff, which is the failure this class exists to avoid, inverted.
    /// </para>
    /// </summary>
    public class RoomHistoryCooldown
    {
        /// <summary>How long a room is skipped after its first miss, in ticks.</summary>
        public const long FirstBackoffTicks = 1000;

        /// <summary>The ceiling on the backoff, so a room is always re-probed eventually.</summary>
        public const long MaxBackoffTicks = 20000;

        private sealed class RoomState
        {
            public int ConsecutiveMisses;
            public long RetryAtTick;
        }

        private readonly ConcurrentDictionary<string, RoomState> _sleeping = new();
        private readonly ConcurrentQueue<(string Room, long Tick)> _pendingMisses = new();

        /// <summary>Rooms currently being skipped. Reported so a shrinking room list is visible.</summary>
        public int SleepingRooms => _sleeping.Count;

        /// <summary>True when this room should be asked for history at this tick.</summary>
        public bool ShouldFetch(string room, long tick)
        {
            return !_sleeping.TryGetValue(room, out var state) || tick >= state.RetryAtTick;
        }

        /// <summary>
        /// Records what a room's fetch returned. Successes take effect immediately; misses are held
        /// until <see cref="EndCycle"/> can say whether the server was answering anyone at all.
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
                    // Capped before shifting: 1000 << 31 would overflow into nonsense, and a room
                    // that has missed 30 times is no more absent than one that missed 5 times.
                    state.ConsecutiveMisses = Math.Min(state.ConsecutiveMisses + 1, 16);
                    var backoff = FirstBackoffTicks << (state.ConsecutiveMisses - 1);
                    if (backoff <= 0 || backoff > MaxBackoffTicks) backoff = MaxBackoffTicks;
                    state.RetryAtTick = miss.Tick + backoff;
                }
            }
        }
    }
}
