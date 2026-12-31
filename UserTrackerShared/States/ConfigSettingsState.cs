using System;
using System.Configuration;
using UserTrackerShared.Helpers;
using AppSettingsReader = UserTrackerShared.Helpers.AppSettingsReader;

namespace UserTrackerShared.States
{
    public static class ConfigSettingsState
    {
        public static bool RunningHistoryTested { get; set; }

        public static string ScreepsToken { get; set; } = string.Empty;
        public static string ScreepsHttpsUrl { get; set; } = string.Empty;
        public static string ScreepsHttpsPrefix { get; set; } = string.Empty;
        public static string ScreepsHttpUrl { get; set; } = string.Empty;
        public static bool ScreepsIsPrivateServer { get; set; }
        public static string ScreepsUsername { get; set; } = string.Empty;
        public static string ScreepsPassword { get; set; } = string.Empty;
        public static string ScreepsShardName { get; set; } = string.Empty;

        public static string ServerName { get; set; } = string.Empty;

        public static bool InfluxDbEnabled { get; set; }
        public static string InfluxDbHost { get; set; } = string.Empty;
        public static string InfluxDbToken { get; set; } = string.Empty;

        public static bool GraphiteDbEnabled { get; set; }
        public static string GraphiteDbHost { get; set; } = string.Empty;
        public static int GraphiteDbPort { get; set; }

        public static bool TimeScaleDbEnabled { get; set; }
        public static int TimeScaleDbPort { get; set; }
        public static string TimeScaleDbHost { get; set; } = string.Empty;
        public static string TimeScaleDbDBName { get; set; } = string.Empty;
        public static string TimeScaleDbUser { get; set; } = string.Empty;
        public static string TimeScaleDbPassword { get; set; } = string.Empty;

        public static bool QuestDbEnabled { get; set; }
        public static bool QuestDbDetailedEnabled { get; set; }
        public static int QuestDbPort { get; set; }
        public static string QuestDbHost { get; set; } = string.Empty;
        public static string QuestDbUser { get; set; } = string.Empty;
        public static string QuestDbPassword { get; set; } = string.Empty;

        public static int PullBackwardsTickAmount { get; set; }
        public static int TicksInObject { get; set; }
        public static int TicksInFile { get; set; }

        /// <summary>
        /// How many history requests may be in flight at once. 484 rooms at 100 concurrent measured
        /// about 1.1s per request and 5.4s per cycle, so this - not the size of the room list - is
        /// what sets the pace. It is raised only as far as the game server beside it can take.
        /// </summary>
        public static int HistoryRequestConcurrency { get; set; }

        /// <summary>
        /// How often the shard is asked for the server's current tick, in seconds. This is also how
        /// long a world reset can go unnoticed: a benchmark of 20 000 ticks at 25ms lasts about
        /// eight minutes, so the old fixed five minutes could cover most of a run. Lower it for a
        /// benchmark tracker; the request is one call per interval.
        /// </summary>
        public static int ServerTimePollSeconds { get; set; }

        /// <summary>
        /// How often the claimed-room list is re-fetched from the server and merged into the rooms
        /// being watched. `Start()` fetches it once, at process boot, and nothing refreshed it after
        /// that - a room whose ownership changed while the process kept running (ours unclaiming and
        /// being reclaimed, or a room a creep merely starts reserving) stayed invisible until the
        /// process restarted. Measured: E6N9 unclaimed and was re-placed hours later; every other
        /// room's rows advanced normally in between, but E6N9 got nothing until a restart.
        ///
        /// Merged additively only - a room dropping out of the response (unclaimed) never removes
        /// it from the watch list, which would blind the tracker to it being reclaimed later. That
        /// asymmetry is deliberate: missing a room briefly is recoverable by the next refresh; losing
        /// the ability to ever notice it being reclaimed is not.
        ///
        /// Default 300 (five minutes) - negligible against a tracker that runs for days. The perf
        /// tracker overrides it to 5, matching SERVER_TIME_POLL_SECONDS there: its runs last minutes,
        /// not days, so a five-minute discovery delay could eat most of a run's usable data for a
        /// room that only appeared partway through it.
        /// </summary>
        public static int RoomListRefreshSeconds { get; set; }

        /// <summary>
        /// How far the observed tick must fall before it counts as a world reset. A stale or cached
        /// reading from the server API is behind by a few ticks; a reset drops to zero from
        /// whatever the run reached. One history file sits comfortably between the two.
        /// </summary>
        public static int RunResetTickThreshold { get; set; }

        /// <summary>
        /// Usernames whose rows are never written. The NPC accounts are not players and their
        /// volume dwarfs the players' - Invader alone wrote 12 288 rows in a window where the
        /// tracked account wrote 36 - so leaving them in makes every unscoped aggregate mostly NPC.
        /// </summary>
        public static HashSet<string> HiddenUsernames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// How many run directories to keep. Each holds per-tick room snapshots when
        /// WRITE_HISTORY_FILES is on, and nothing else deletes them - one overnight run reached
        /// 816 MB. 0 keeps everything.
        /// </summary>
        public static int RunHistoryKeep { get; set; }
        /// <summary>Tick speed and CPU of every player, from screepsmod-admin-utils, once a minute.</summary>
        public static bool AdminUtilsStats { get; set; }

        /// <summary>Stamp rows with the time a tick really ran, for a server whose history carries a clock of its own.</summary>
        public static bool StampWithOwnClock { get; set; }
        public static bool GetAllUsers { get; set; }
        public static bool StartsShards { get; set; }
        public static string LogsFolder { get; set; } = string.Empty;

        public static bool WriteHistoryFiles { get; set; }
        public static bool WriteHistoryProperties { get; set; }
        public static bool RunHistoryEnabled { get; set; }
        public static string RunVersion { get; set; } = string.Empty;

        /// <summary>
        /// A file holding the version for the next run - the bot build hash, typically written by
        /// the benchmark runner just before it starts. Read when a run begins; RUN_VERSION is used
        /// when it is unset, missing or empty.
        /// </summary>
        public static string RunVersionFile { get; set; } = string.Empty;

        /// <summary>
        /// A file holding the benchmark profile (lane) of the next run, written by the runner beside
        /// the version file. Read when a run begins; a missing, unreadable or empty file means the
        /// run carries no profile, so its rows have no run_profile.
        /// </summary>
        public static string RunProfileFile { get; set; } = string.Empty;
        public static string ObjectsFolder { get; set; } = string.Empty;
        public static bool LiveAssertRoomHistory { get; set; }

        public static void Init()
        {
            Init(new AppSettingsReader(ConfigurationManager.AppSettings));
        }

        private static void Init(AppSettingsReader reader)
        {
            RunningHistoryTested = reader.GetRequiredBool("RUNNING_HISTORY_TESTED");

            ScreepsToken = reader.GetString("SCREEPS_API_TOKEN");
            ScreepsHttpsUrl = reader.GetString("SCREEPS_API_HTTPS_URL");
            ScreepsHttpsPrefix = reader.GetString("SCREEPS_API_HTTPS_PREFIX");
            ScreepsHttpUrl = reader.GetString("SCREEPS_API_HTTP_URL");
            ScreepsIsPrivateServer = ScreepsHttpsUrl != "https://screeps.com";
            ScreepsUsername = reader.GetString("SCREEPS_API_USERNAME");
            ScreepsPassword = reader.GetString("SCREEPS_API_PASSWORD");
            ScreepsShardName = reader.GetString("SCREEPS_SHARDNAME");

            ServerName = reader.GetString("SERVER_NAME");

            InfluxDbEnabled = reader.GetRequiredBool("INFLUXDB_ENABLED");
            InfluxDbHost = reader.GetString("INFLUXDB_HOST");
            InfluxDbToken = reader.GetString("INFLUXDB_TOKEN");

            GraphiteDbEnabled = reader.GetRequiredBool("GRAPHITE_ENABLED");
            GraphiteDbHost = reader.GetString("GRAPHITE_HOST");
            GraphiteDbPort = reader.GetRequiredInt("GRAPHITE_PORT");

            TimeScaleDbEnabled = reader.GetRequiredBool("TIMESCALE_ENABLED");
            TimeScaleDbHost = reader.GetString("TIMESCALE_HOST");
            TimeScaleDbPort = reader.GetRequiredInt("TIMESCALE_PORT");
            TimeScaleDbDBName = reader.GetString("TIMESCALE_DB");
            TimeScaleDbUser = reader.GetString("TIMESCALE_USERNAME");
            TimeScaleDbPassword = reader.GetString("TIMESCALE_PASSWORD");

            QuestDbEnabled = reader.GetRequiredBool("QUESTDB_ENABLED");
            QuestDbDetailedEnabled = reader.GetBool("QUESTDB_DETAILED_ENABLED", false);
            QuestDbHost = reader.GetString("QUESTDB_HOST");
            QuestDbPort = reader.GetRequiredInt("QUESTDB_PORT");
            QuestDbUser = reader.GetString("QUESTDB_USERNAME");
            QuestDbPassword = reader.GetString("QUESTDB_PASSWORD");

            PullBackwardsTickAmount = reader.GetRequiredInt("PULL_BACKWARDS_TICK_AMOUNT");
            TicksInFile = reader.GetRequiredInt("TICKS_IN_FILE");
            HistoryRequestConcurrency = reader.GetInt("HISTORY_REQUEST_CONCURRENCY", 100);
            ServerTimePollSeconds = reader.GetInt("SERVER_TIME_POLL_SECONDS", 300);
            RoomListRefreshSeconds = reader.GetInt("ROOM_LIST_REFRESH_SECONDS", 300);
            RunResetTickThreshold = reader.GetInt("RUN_RESET_TICK_THRESHOLD", 100);
            RunHistoryKeep = reader.GetInt("RUN_HISTORY_KEEP", 10);
            HiddenUsernames = new HashSet<string>(
                reader.GetString("HIDDEN_USERNAMES", "Screeps,Invader")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
            TicksInObject = reader.GetRequiredInt("TICKS_IN_OBJECT");
            ValidateTickWindows();
            GetAllUsers = reader.GetRequiredBool("GET_ALL_USERS");
            AdminUtilsStats = reader.GetBool("ADMIN_UTILS_STATS", false);
            StampWithOwnClock = reader.GetBool("STAMP_WITH_OWN_CLOCK", false);
            StartsShards = reader.GetRequiredBool("START_SHARDS");
            LogsFolder = reader.GetRequiredString("LOGS_FOLDER");
            ObjectsFolder = reader.GetRequiredString("OBJECTS_FOLDER");

            WriteHistoryFiles = reader.GetRequiredBool("WRITE_HISTORY_FILES");
            WriteHistoryProperties = reader.GetRequiredBool("WRITE_HISTORY_PROPERTIES");
            RunHistoryEnabled = reader.GetBool("RUN_HISTORY_ENABLED", false);
            RunVersion = reader.GetString("RUN_VERSION").Trim();
            RunVersionFile = reader.GetString("RUN_VERSION_FILE").Trim();
            RunProfileFile = reader.GetString("RUN_PROFILE_FILE").Trim();
            LiveAssertRoomHistory = reader.GetRequiredBool("LIVE_ASSERT_ROOM_HISTORY");
        }

        public static void InitTest(AppSettingsSection appSettingsSection)
        {
            var settings = appSettingsSection.Settings;
            TicksInFile = Convert.ToInt32(settings["TICKS_IN_FILE"].Value);
            TicksInObject = Convert.ToInt32(settings["TICKS_IN_OBJECT"].Value);
            ValidateTickWindows();
        }

        internal static void ValidateTickWindows()
        {
            if (TicksInFile <= 0 || TicksInObject <= 0 ||
                (TicksInObject % TicksInFile != 0 && TicksInFile % TicksInObject != 0))
            {
                throw new ArgumentException(
                    "TICKS_IN_FILE and TICKS_IN_OBJECT must be positive; TICKS_IN_OBJECT must be " +
                    "a multiple or an exact divisor of TICKS_IN_FILE.");
            }
        }
    }
}
