namespace UserTrackerShared.Helpers
{
    /// <summary>
    /// When each tick ran by this computer's clock, for a server that writes a clock of its own into
    /// its history. Filled from the server's tick each time it is asked; ticks in between are spread
    /// evenly, and ticks from before the first time are counted back at the speed seen so far.
    /// </summary>
    public sealed class ObservedTickTimes
    {
        private const int MaxSamples = 2000;
        private readonly List<(long Tick, long Millis)> _samples = new();
        private readonly object _lock = new();

        public void Observe(long tick, long millis)
        {
            lock (_lock)
            {
                // A world that was reset starts its ticks again, and the old ones say nothing about it.
                if (_samples.Count > 0 && tick < _samples[^1].Tick) _samples.Clear();
                if (_samples.Count > 0 && (tick == _samples[^1].Tick || millis <= _samples[^1].Millis)) return;
                if (_samples.Count == MaxSamples) _samples.RemoveAt(0);
                _samples.Add((tick, millis));
            }
        }

        /// <summary>The time a tick ran in milliseconds, or null when no tick was seen yet.</summary>
        public long? At(long tick)
        {
            lock (_lock)
            {
                if (_samples.Count == 0) return null;
                var first = _samples[0];
                var last = _samples[^1];
                if (tick >= last.Tick) return last.Millis;
                if (tick <= first.Tick)
                {
                    if (_samples.Count == 1) return first.Millis;
                    return first.Millis - (long)((first.Tick - tick) * ((double)(last.Millis - first.Millis) / (last.Tick - first.Tick)));
                }

                var low = 0;
                var high = _samples.Count - 1;
                while (high - low > 1)
                {
                    var middle = (low + high) / 2;
                    if (_samples[middle].Tick <= tick) low = middle;
                    else high = middle;
                }

                var (fromTick, fromMillis) = _samples[low];
                var (toTick, toMillis) = _samples[high];
                return fromMillis + (long)((tick - fromTick) * ((double)(toMillis - fromMillis) / (toTick - fromTick)));
            }
        }
    }
}
