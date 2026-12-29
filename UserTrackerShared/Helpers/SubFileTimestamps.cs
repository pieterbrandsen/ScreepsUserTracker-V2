namespace UserTrackerShared.Helpers
{
    /// <summary>
    /// Gives each sub-file window its own timestamp.
    ///
    /// <para>
    /// A history file covers TICKS_IN_FILE ticks and carries exactly one timestamp: when it was
    /// written. In a 100/10 profile the ten windows inside it all inherited that instant, so ten
    /// distinct observations landed on one point in time. Anything keyed on time - a Grafana panel,
    /// an alert, `last()` - then saw one of them and silently dropped nine, which made the profile
    /// look like it was doing nothing while the rows were there all along.
    /// </para>
    /// <para>
    /// The spacing is measured rather than assumed: the gap to the previous file for the same room
    /// is how long TICKS_IN_FILE actually took, so one window is that gap divided by the number of
    /// windows. A constant would be wrong precisely when it matters - tick duration stretches under
    /// load, and that stretching is one of the things being tracked.
    /// </para>
    /// <para>
    /// The last window keeps the file's own timestamp. That leaves the 100/100 profile byte for byte
    /// as it was, and keeps every series ending where its file says it ended.
    /// </para>
    /// </summary>
    public static class SubFileTimestamps
    {
        /// <summary>
        /// Beyond this, a gap is not a tick rate: it is a restart, a replay, a paused world or a
        /// room that produced no file last time. Spreading across it would invent timestamps for
        /// windows that never ran, so the file's own timestamp is used instead.
        /// </summary>
        public const long MaxPlausibleFileGapMillis = 10 * 60 * 1000;

        /// <summary>
        /// The timestamp for one window inside a file.
        /// </summary>
        /// <param name="fileTimestamp">When this file was written, in milliseconds.</param>
        /// <param name="previousFileTimestamp">
        /// When the immediately preceding file for the same room was written, or 0 when there was
        /// none - the first file of a run, or after a gap.
        /// </param>
        /// <param name="windowIndex">0-based index of the window within the file.</param>
        /// <param name="windowCount">How many windows the file is divided into.</param>
        public static long ForWindow(long fileTimestamp, long previousFileTimestamp, int windowIndex, int windowCount)
        {
            if (windowCount <= 1 || windowIndex >= windowCount - 1 || windowIndex < 0)
            {
                return fileTimestamp;
            }

            var gap = fileTimestamp - previousFileTimestamp;
            if (previousFileTimestamp <= 0 || gap <= 0 || gap > MaxPlausibleFileGapMillis)
            {
                return fileTimestamp;
            }

            var step = gap / windowCount;
            return fileTimestamp - (windowCount - 1 - windowIndex) * step;
        }
    }
}
