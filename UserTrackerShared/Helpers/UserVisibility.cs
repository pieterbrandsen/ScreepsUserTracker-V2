namespace UserTrackerShared.Helpers
{
    /// <summary>
    /// Which usernames never reach the sinks.
    ///
    /// <para>
    /// The NPC accounts are not players and their volume dwarfs the players': measured on the
    /// private server over one window, Invader wrote 12 288 rows and Screeps 436, against 36 for the
    /// account actually being tracked. Leaving them in means every unscoped aggregate is mostly NPC,
    /// and every dashboard has to remember to exclude them.
    /// </para>
    /// <para>
    /// This hides rows *attributed to* those users - the rooms they own, and their own user and
    /// global contributions. It does not hide their effect on a tracked player: invaders inside our
    /// room are counted in that room's row, under our name, which is where that fact belongs.
    /// </para>
    /// </summary>
    public static class UserVisibility
    {
        /// <summary>
        /// True when rows attributed to this username should not be written at all. An empty name is
        /// visible: an unowned room is a real observation, not an NPC.
        /// </summary>
        public static bool IsHidden(string? username)
        {
            if (string.IsNullOrWhiteSpace(username)) return false;
            return States.ConfigSettingsState.HiddenUsernames.Contains(username.Trim());
        }
    }
}
