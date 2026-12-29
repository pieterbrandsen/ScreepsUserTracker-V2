using System.Collections.Concurrent;

namespace UserTrackerShared.Helpers
{
    /// <summary>
    /// History files that were asked for and did not arrive, so they can be asked for again.
    ///
    /// <para>
    /// `/room-history` answers 500 both for a room that holds no record and for a file the server
    /// has not written yet, and the tracker cannot tell them apart from one answer. Treating every
    /// 500 as "nothing here" is what keeps a cycle fast - most rooms on a server hold nothing and
    /// answer 500 forever - but it also advanced the cursor past files that did exist a moment
    /// later, and nothing ever went back for them.
    /// </para>
    /// <para>
    /// Measured on a 25 000-tick benchmark: ticks 24 400-24 490 were missing from QuestDB while the
    /// server still answered 200 with 2 235 bytes for that file. Twenty windows of a run, lost to
    /// one bad moment under load.
    /// </para>
    /// <para>
    /// Only rooms that were producing data one file ago are queued. A room that has never had
    /// anything is not suddenly suspicious for having nothing now, and retrying those is exactly the
    /// five-seconds-per-room cost the plain-500 rule removed.
    /// </para>
    /// </summary>
    public sealed class PendingHistoryFiles
    {
        private readonly ConcurrentDictionary<(string Room, long File), int> _pending = new();
        private readonly ConcurrentDictionary<string, long> _lastGood = new();
        private readonly int _maxAttempts;
        private readonly int _maxPerCycle;

        /// <param name="maxAttempts">
        /// Attempts before a file is accepted as genuinely absent. Each one is a later cycle, so
        /// five spans a couple of minutes on a fast poll - long enough for a write that was merely
        /// late, short enough that a file which will never exist stops costing anything.
        /// </param>
        /// <param name="maxPerCycle">
        /// A ceiling on retries per cycle, so a backlog cannot crowd out the live windows the
        /// tracker is there to follow.
        /// </param>
        public PendingHistoryFiles(int maxAttempts = 5, int maxPerCycle = 50)
        {
            _maxAttempts = Math.Max(1, maxAttempts);
            _maxPerCycle = Math.Max(1, maxPerCycle);
        }

        public int Count => _pending.Count;

        /// <summary>The file arrived. The room counts as live, and any pending entry for it is done.</summary>
        public void Succeeded(string room, long file)
        {
            _lastGood[room] = Math.Max(file, _lastGood.TryGetValue(room, out var previous) ? previous : long.MinValue);
            _pending.TryRemove((room, file), out _);
        }

        /// <summary>
        /// The file did not arrive. Queued for another attempt only when this room had data in the
        /// previous file; returns whether it was queued.
        /// </summary>
        public bool Missed(string room, long file, long ticksInFile)
        {
            if (!_lastGood.TryGetValue(room, out var last)) return false;
            if (last < file - ticksInFile) return false;
            return _pending.TryAdd((room, file), 0);
        }

        /// <summary>
        /// The server said this file is not written yet, rather than leaving it to be guessed from
        /// a 500. Queued whatever this room has produced before: a server that can distinguish the
        /// cases is not guessing, so the "was it live a file ago?" filter above would only throw
        /// away an answer it gave us. Returns whether it was queued.
        /// </summary>
        public bool Queue(string room, long file)
        {
            return _pending.TryAdd((room, file), 0);
        }

        /// <summary>
        /// The server said this file will never exist - a room that simply went quiet. Forgotten
        /// without counting as a loss, so the error the caller logs on giving up keeps meaning
        /// something.
        /// </summary>
        public void Dropped(string room, long file)
        {
            _pending.TryRemove((room, file), out _);
        }

        /// <summary>Files worth another attempt now: older than the file being read, oldest first.</summary>
        public IReadOnlyList<(string Room, long File)> Due(long beforeFile)
        {
            return _pending.Keys
                .Where(key => key.File < beforeFile)
                .OrderBy(key => key.File)
                .ThenBy(key => key.Room, StringComparer.Ordinal)
                .Take(_maxPerCycle)
                .ToList();
        }

        /// <summary>
        /// Records an attempt. False when this was the last one allowed, in which case the entry is
        /// dropped and the caller should say so out loud - the data is gone, and a hole nobody
        /// mentions is how the first one went unnoticed.
        /// </summary>
        public bool Attempted(string room, long file)
        {
            var attempts = _pending.AddOrUpdate((room, file), 1, (_, value) => value + 1);
            if (attempts < _maxAttempts) return true;
            _pending.TryRemove((room, file), out _);
            return false;
        }

        /// <summary>Forgets everything, for a world that restarted underneath us.</summary>
        public void Clear()
        {
            _pending.Clear();
            _lastGood.Clear();
        }
    }
}
