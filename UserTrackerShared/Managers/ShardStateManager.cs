using System.Collections.Concurrent;
using System.Diagnostics;
using UserTrackerShared.DBClients;
using UserTrackerShared.Helpers;
using UserTrackerShared.Models;
using UserTrackerShared.States;
using UserTrackerShared.Models.ScreepsAPI;
using UserTrackerShared.Utilities;
using Timer = System.Timers.Timer;

namespace UserTrackerShared.Managers
{
    public class ShardStateManager
    {
        private readonly Serilog.ILogger _shardLogger = Logger.GetLogger(LogCategory.Shard);
        private readonly Serilog.ILogger _performanceLogger = Logger.GetLogger(LogCategory.PullPerformance);
        private Timer? _setTimeTimer;
        private Timer? _roomListTimer;
        private int _syncGeneration;
        private bool _syncRequested;

        public ShardStateManager(string Name)
        {
            _shardLogger.Information($"Creating ShardStateManager for {Name}");
            this.Name = Name;
        }
        public async void Start()
        {
            while (true)
            {
                try
                {
                    _shardLogger.Information($"Starting ShardStateManager for {Name}");
                    var loaded = await RefreshRoomsAsync();
                    if (!loaded)
                    {
                        _shardLogger.Warning("Unable to load map stats for shard {Shard}; retrying in 30 seconds", Name);
                        await Task.Delay(TimeSpan.FromSeconds(30));
                        continue;
                    }

                    _shardLogger.Information($"Loaded Shard {Name} with rooms {Rooms.Count}");
                    _ = StartUpdate();

                    // Also the worst-case delay before a world reset is noticed, so it is
                    // configurable rather than a literal five minutes.
                    _setTimeTimer = new Timer(Math.Max(1, ConfigSettingsState.ServerTimePollSeconds) * 1000);
                    _setTimeTimer.Elapsed += (s, e) => _ = StartUpdate();
                    _setTimeTimer.AutoReset = true;
                    _setTimeTimer.Enabled = true;

                    // The initial load above is a one-time snapshot; without this, a room whose
                    // ownership changes after Start() returns - ours unclaiming and later being
                    // reclaimed, or a room a creep merely starts reserving - stays unwatched for the
                    // rest of the process's life.
                    _roomListTimer = new Timer(Math.Max(1, ConfigSettingsState.RoomListRefreshSeconds) * 1000);
                    _roomListTimer.Elapsed += (s, e) => _ = RefreshRoomsAsync();
                    _roomListTimer.AutoReset = true;
                    _roomListTimer.Enabled = true;
                    return;
                }
                catch (Exception ex)
                {
                    _shardLogger.Error(ex, "Error starting ShardStateManager for {Shard}; retrying in 30 seconds", Name);
                    await Task.Delay(TimeSpan.FromSeconds(30));
                }
            }
        }

        /// <summary>
        /// Fetches the claimed-room list and merges it into <see cref="Rooms"/> and
        /// <see cref="GameState.Users"/>, additively only. Used both for the initial load in
        /// <see cref="Start"/> and by <see cref="_roomListTimer"/> afterward - the same merge, run
        /// again, is what turns a one-time snapshot into something that stays current.
        /// </summary>
        /// <returns>False when the server could not be reached; the caller decides how to retry.</returns>
        internal async Task<bool> RefreshRoomsAsync()
        {
            var response = await MapStatsFetcher(Name, "claim0");
            if (response == null) return false;

            foreach (var room in response.Rooms)
            {
                if (!Rooms.Contains(room.Key))
                {
                    Rooms.Add(room.Key);
                    _shardLogger.Information($"Added room {room.Key} to shard {Name}");
                }
            }
            foreach (var (userId, user) in response.Users)
            {
                if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(user.Username))
                {
                    continue;
                }

                user.Id = userId;
                GameState.Users.TryAdd(userId, user);
            }
            _ = MergeInitialUsersAsync(response.Users);
            return true;
        }

        private async Task MergeInitialUsersAsync(IReadOnlyDictionary<string, ScreepsUser> users)
        {
            try
            {
                var mergedUsers = await GameState.MergeUsersRefetchingAsync(users);
                _shardLogger.Information("Merged {UserCount} users from initial map stats for shard {Shard}", mergedUsers, Name);
            }
            catch (Exception ex)
            {
                _shardLogger.Error(ex, "Error merging users from initial map stats for shard {Shard}", Name);
            }
        }

        public string Name { get; set; }
        private long? LastSyncTime { get; set; }
        public long Time { get; set; }
        public List<string> Rooms { get; set; } = [];

        // Timestamps of the immediately preceding file, so each window inside the current one can
        // be placed in time instead of stacked on the file's single instant. Only one file is kept:
        // if the previous file is missing, the gap says nothing about how long these ticks took.
        private readonly Dictionary<string, long> _previousFileTimestamps = [];
        private long _previousFileTick = long.MinValue;

        // Files a live room did not answer for. `/room-history` cannot say whether a file is absent
        // or merely late, so one answer is not enough to move past it.
        private readonly PendingHistoryFiles _pendingFiles = new();
        public bool IsSyncing = false;
        private ConcurrentDictionary<long, ConcurrentDictionary<string, ScreepsRoomHistoryDto>> dataByWindow = new();

        // A test seam, same shape as the writers below: the real implementation by default, swapped
        // for a fake in tests so RefreshRoomsAsync's merge logic can be exercised without a server.
        internal Func<string, string, Task<MapStatsResponse?>> MapStatsFetcher { get; set; } =
            async (shard, statName) => (MapStatsResponse?)await ScreepsAPI.GetAllMapStats(shard, statName);
        internal Func<string, string, long, long, ScreepsRoomHistoryDto, string, Task> RoomHistoryWriter { get; set; } = DBClient.WriteScreepsRoomHistory;
        internal Action<string, string, long, long, ScreepsRoomHistoryDto, string> UserHistoryWriter { get; set; } = DBClient.WriteScreepsUserHistory;
        internal Action<string, long, long, ScreepsRoomHistoryDto, string> GlobalHistoryWriter { get; set; } = DBClient.WriteScreepsGlobalHistory;
        internal Func<string, Task<long?>> LastSyncedTickReader { get; set; } = DBClient.GetLastSyncedTick;
        internal Action<string, long> SyncCursorWriter { get; set; } = HistorySyncCursor.Write;

        // Consulted at most once per process lifetime, on the very first sync only - never again,
        // even though a mid-life world reset also sets LastSyncTime to null (see ObserveServerTime).
        // Resuming from the database there would be wrong: that reset means the world's own clock
        // just moved backwards, so whatever the database last held is no longer where the live
        // clock is heading, and a naive resume there could park the cursor ahead of it permanently.
        private bool _dbResumeAttempted;


        public async Task StartUpdate()
        {
            var timeResponse = await ScreepsAPI.GetTimeOfShard(Name);
            if (timeResponse != null && Time != timeResponse.Time)
            {
                ObserveServerTime(timeResponse.Time);
                _ = StartSync();
            }
        }

        private readonly ObservedTickTimes _tickTimes = new();

        /// <summary>The time to store a window under: the one worked out from the files, or when its last tick really ran.</summary>
        private long StampOf(long windowStart, long fromFiles) =>
            ConfigSettingsState.StampWithOwnClock
                ? _tickTimes.At(windowStart + ConfigSettingsState.TicksInObject) ?? fromFiles
                : fromFiles;

        internal bool ObserveServerTime(long observedTime)
        {
            _tickTimes.Observe(observedTime, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var clockMovedBackwards = Time > 0 && observedTime < Time;
            var observation = RunHistoryManager.ObserveTick(Name, observedTime);
            var resetDetected = clockMovedBackwards || observation.DetectedReset;

            Time = observedTime;
            if (!resetDetected) return false;

            Interlocked.Increment(ref _syncGeneration);
            LastSyncTime = null;
            _pendingFiles.Clear();
            dataByWindow = new();
            _syncRequested = IsSyncing;
            if (ConfigSettingsState.RunHistoryEnabled)
            {
                _shardLogger.Warning(
                    "Detected tick reset for shard {Shard}; starting run {RunId} ({RunVersion}) at observed tick {Tick}",
                    Name,
                    observation.Run.RunId,
                    observation.Run.Version,
                    observedTime);
            }
            else
            {
                _shardLogger.Warning(
                    "Detected tick reset for shard {Shard}; resetting the history synchronization cursor at observed tick {Tick}",
                    Name,
                    observedTime);
            }
            return true;
        }

        /// <summary>
        /// Asks again for the files a live room did not answer for.
        ///
        /// <para>
        /// A 500 from `/room-history` means "no record" and also "not written yet", and the tracker
        /// used to take the first reading and move on. Measured on a 25 000-tick benchmark: ticks
        /// 24 400-24 490 were absent from the database while the server answered 200 for that file
        /// afterwards - a hole no later cycle would ever have filled.
        /// </para>
        /// </summary>
        private async Task RetryPendingFilesAsync(
            long currentFile,
            ConcurrentDictionary<long, ConcurrentDictionary<string, ScreepsRoomHistoryDto>> windowData,
            RunHistoryInfo run)
        {
            var due = _pendingFiles.Due(currentFile);
            if (due.Count == 0) return;

            foreach (var (room, file) in due)
            {
                int status;
                try
                {
                    status = await RoomDataHelper.GetAndHandleRoomData(Name, room, file, windowData, run.RunId);
                }
                catch (Exception ex)
                {
                    _shardLogger.Error(ex, "Error retrying room {Room} for tick {Tick}", room, file);
                    status = 500;
                }

                if (status == 200)
                {
                    _pendingFiles.Succeeded(room, file);
                    _shardLogger.Warning(
                        "Recovered history for {Shard}/{Room} at tick {Tick} on a later attempt",
                        Name, room, file);
                    continue;
                }

                // A server that can say so has now said this file will never exist - a room that
                // went quiet between one window and the next. Dropping it here rather than
                // spending the remaining attempts on it keeps the error below meaning a real loss.
                if (HistoryResponse.Classify(status) == HistoryOutcome.Absent)
                {
                    _pendingFiles.Dropped(room, file);
                    continue;
                }

                // Said out loud when it is finally given up on: the run is short those ticks, and a
                // hole nobody mentions is how the first one went unnoticed for a week.
                if (!_pendingFiles.Attempted(room, file))
                {
                    _shardLogger.Error(
                        "No history for {Shard}/{Room} at tick {Tick} after every attempt; those ticks are lost",
                        Name, room, file);
                }
            }
        }

        internal long GetSyncTime()
        {
            var availableTime = Math.Max(0, Time - 500);
            return availableTime - availableTime % ConfigSettingsState.TicksInFile;
        }

        internal async Task StartSync()
        {
            if (IsSyncing)
            {
                _syncRequested = true;
                return;
            }
            ConfigSettingsState.ValidateTickWindows();
            var generation = Volatile.Read(ref _syncGeneration);
            var run = RunHistoryManager.GetCurrent(Name);
            var windowData = dataByWindow;
            var syncTime = GetSyncTime();
            if (LastSyncTime == null)
            {
                // The floor: however good a resume point the database offers, it is never trusted
                // further back than this. A tracker that was down for a month resumes at "the
                // configured cap", not at whatever ancient tick the database happens to remember.
                var start = Math.Max(0, syncTime - ConfigSettingsState.PullBackwardsTickAmount);

                if (!_dbResumeAttempted)
                {
                    _dbResumeAttempted = true;
                    var lastSynced = await LastSyncedTickReader(Name);
                    // Only trusted when it is strictly before the live clock. Equal or later means
                    // the data is from a different world under the same shard name - true of every
                    // perf-server benchmark, which reuses "shard" for every run - and resuming there
                    // would park the cursor at or ahead of a clock that will never reach it.
                    if (lastSynced.HasValue && lastSynced.Value < syncTime)
                    {
                        start = Math.Max(lastSynced.Value, start);
                    }
                }

                // Begin on both a file and an output-window boundary, including at startup.
                var alignment = Math.Max(ConfigSettingsState.TicksInFile, ConfigSettingsState.TicksInObject);
                LastSyncTime = start - start % alignment;
            }

            var ticksToBeSynced = syncTime - LastSyncTime.Value;
            if (ticksToBeSynced <= 0) return;
            IsSyncing = true;

            var message = $"Syncing Shard {Name} for {ticksToBeSynced} ticks and {Rooms.Count} rooms, last sync time was {LastSyncTime}, current sync time is {syncTime}";
            _shardLogger.Warning(message);

            try
            {
                for (long i = LastSyncTime.Value; i < syncTime; i += ConfigSettingsState.TicksInFile)
                {
                    var resultCodes = new ConcurrentDictionary<int, int>();

                    var mainStopwatch = Stopwatch.StartNew();
                    var tasks = new List<Task>();

                    // ScreepsAPI bounds active HTTP requests. Do not hold another slot
                    // across retry delays: missing rooms would block subsequent rooms.
                    foreach (var room in Rooms)
                    {
                        tasks.Add(Task.Run(async () =>
                        {
                            try
                            {
                                var statusResult = await RoomDataHelper.GetAndHandleRoomData(Name, room, i, windowData, run.RunId);
                                resultCodes.AddOrUpdate(statusResult, 1, (key, value) => value + 1);
                                switch (HistoryResponse.Classify(statusResult))
                                {
                                    case HistoryOutcome.Data:
                                        _pendingFiles.Succeeded(room, i);
                                        break;
                                    case HistoryOutcome.Absent:
                                        // The server can tell the cases apart and says this window
                                        // holds nothing for this room. Nothing to come back for.
                                        break;
                                    case HistoryOutcome.AskAgain:
                                        _pendingFiles.Queue(room, i);
                                        break;
                                    default:
                                        _pendingFiles.Missed(room, i, ConfigSettingsState.TicksInFile);
                                        break;
                                }
                            }
                            catch (Exception ex)
                            {
                                _shardLogger.Error(ex, "Error processing room {Room} for tick {Tick}", room, i);
                                resultCodes.AddOrUpdate(500, 1, (key, value) => value + 1); // Error code
                                _pendingFiles.Missed(room, i, ConfigSettingsState.TicksInFile);
                            }
                        }));
                    }
                    await Task.WhenAll(tasks);
                    // Before the write below rather than after it: a file that arrives on a second
                    // attempt lands in the same window buffer and is written with its own tick, in
                    // this pass. Waiting would mean holding it until some later file's write.
                    await RetryPendingFilesAsync(i, windowData, run);

                    var fileEnd = i + ConfigSettingsState.TicksInFile;
                    var windowCount = Math.Max(1, ConfigSettingsState.TicksInFile / Math.Max(1, ConfigSettingsState.TicksInObject));
                    var hasPreviousFile = _previousFileTick == i - ConfigSettingsState.TicksInFile;
                    var thisFileTimestamps = new Dictionary<string, long>();
                    long PreviousFor(string key) => hasPreviousFile && _previousFileTimestamps.TryGetValue(key, out var previous) ? previous : 0;
                    foreach (var windowStart in windowData.Keys.OrderBy(tick => tick))
                    {
                        if (windowStart + ConfigSettingsState.TicksInObject > fileEnd) break;
                        if (!windowData.TryRemove(windowStart, out var dataByRoom)) continue;
                        var globalData = new ScreepsRoomHistoryDto();
                        var dataByUser = new Dictionary<string, ScreepsRoomHistoryDto>();

                        // Relative to the window's own file: a window recovered from an earlier
                        // file is written in this pass, and (windowStart - i) would be negative.
                        var windowIndex = (int)((windowStart % Math.Max(1, ConfigSettingsState.TicksInFile))
                            / Math.Max(1, ConfigSettingsState.TicksInObject));
                        var roomDataSnapshot = dataByRoom.ToArray();
                        foreach (var kvp in roomDataSnapshot)
                        {
                            try
                            {
                                var roomData = kvp.Value;
                                // Hidden accounts are dropped here rather than in each sink, so
                                // the room row, the user aggregate and the global aggregate all
                                // agree. Their effect on a tracked player survives: invaders in
                                // our room are counted in our room's row, under our name.
                                var owner = !string.IsNullOrEmpty(roomData.UserId)
                                    && GameState.Users.TryGetValue(roomData.UserId, out var ownerUser)
                                        ? ownerUser.Username
                                        : string.Empty;
                                if (UserVisibility.IsHidden(owner)) continue;
                                var roomStamp = SubFileTimestamps.ForWindow(roomData.TimeStamp, PreviousFor("room:" + kvp.Key), windowIndex, windowCount);
                                thisFileTimestamps["room:" + kvp.Key] = roomData.TimeStamp;
                                await RoomHistoryWriter(Name, kvp.Key, windowStart, StampOf(windowStart, roomStamp), roomData, run.RunId);

                                if (!string.IsNullOrEmpty(roomData.UserId) && GameState.Users.TryGetValue(roomData.UserId, out ScreepsUser? user))
                                {
                                    var username = user.Username;
                                    if (!dataByUser.TryGetValue(username, out var userData))
                                    {
                                        userData = new ScreepsRoomHistoryDto();
                                        dataByUser[username] = userData;
                                    }
                                    userData.Combine(roomData);
                                }
                            }
                            catch (Exception ex)
                            {
                                _shardLogger.Error(ex, "Error uploading room data for {Room}", kvp.Key);
                            }
                        }

                        foreach (var userKvp in dataByUser)
                        {
                            try
                            {
                                var userStamp = SubFileTimestamps.ForWindow(userKvp.Value.TimeStamp, PreviousFor("user:" + userKvp.Key), windowIndex, windowCount);
                                thisFileTimestamps["user:" + userKvp.Key] = userKvp.Value.TimeStamp;
                                UserHistoryWriter(Name, userKvp.Key, windowStart, StampOf(windowStart, userStamp), userKvp.Value, run.RunId);
                                globalData.Combine(userKvp.Value);
                            }
                            catch (Exception ex)
                            {
                                _shardLogger.Error(ex, "Error uploading user data for {User}", userKvp.Key);
                            }
                        }

                        if (dataByUser.Count > 0)
                        {
                            var globalStamp = SubFileTimestamps.ForWindow(globalData.TimeStamp, PreviousFor("global"), windowIndex, windowCount);
                            thisFileTimestamps["global"] = globalData.TimeStamp;
                            GlobalHistoryWriter(Name, windowStart, StampOf(windowStart, globalStamp), globalData, run.RunId);
                        }
                    }
                    // Remembered after the file rather than during it: the windows inside a file must
                    // measure against the file before, not against themselves.
                    _previousFileTimestamps.Clear();
                    foreach (var stamp in thisFileTimestamps) _previousFileTimestamps[stamp.Key] = stamp.Value;
                    _previousFileTick = i;

                    if (generation != Volatile.Read(ref _syncGeneration)) return;
                    LastSyncTime = fileEnd;
                    // This is deliberately after every room and aggregate for the file. On a
                    // restart we may repeat an interrupted file, but we must never skip one whose
                    // writes had not completed. Unlike querying max(tick) from the history table,
                    // this tiny cursor is constant-time even when that table contains hundreds of
                    // millions of rows.
                    SyncCursorWriter(Name, LastSyncTime.Value);

                    mainStopwatch.Stop();
                    var totalMilliseconds = mainStopwatch.ElapsedMilliseconds;
                    var ticksBehind = GetSyncTime() - i;

                    DBClient.WritePerformanceData(new PerformanceClassDto
                    {
                        Shard = Name,
                        RunId = run.RunId,
                        RunVersion = run.Version,
                        RunProfile = run.Profile,
                        Tick = i,
                        TicksBehind = ticksBehind,
                        TimeTakenMs = totalMilliseconds,
                        TotalRooms = Rooms.Count,
                        ResultCodes = resultCodes
                    });
                    try
                    {
                        var totalMicroSeconds = totalMilliseconds * 1000;
                        var performanceLogMessage = $"{Name}:{i} took {totalMilliseconds} milliseconds, is {ticksBehind} ticks behind and took {Math.Round(Convert.ToDouble(totalMicroSeconds / Rooms.Count), 2)} microseconds per room on average";
                        _performanceLogger.Information(performanceLogMessage);
                        Screen.AddLog(performanceLogMessage);
                    }
                    catch (Exception)
                    {
                        // Accepted
                    }
                }
                if (generation == Volatile.Read(ref _syncGeneration)) LastSyncTime = syncTime;
            }
            catch (Exception ex)
            {
                _shardLogger.Error(ex, $"Error syncing shard {Name}: {ex.Message}");
            }
            finally
            {
                IsSyncing = false;
                if (_syncRequested)
                {
                    _syncRequested = false;
                    _ = StartSync();
                }
            }
        }
    }
}
