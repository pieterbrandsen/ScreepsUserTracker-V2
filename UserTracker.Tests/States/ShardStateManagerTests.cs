using System.Collections.Concurrent;
using System.Net;
using Newtonsoft.Json.Linq;
using UserTrackerShared.Helpers;
using UserTrackerShared.Managers;
using UserTrackerShared.Models;
using UserTrackerShared.States;

namespace UserTracker.Tests.States;

public class ShardStateManagerTests : IDisposable
{
    private readonly int previousFile = ConfigSettingsState.TicksInFile;
    private readonly int previousWindow = ConfigSettingsState.TicksInObject;
    private readonly int previousPull = ConfigSettingsState.PullBackwardsTickAmount;
    private readonly bool previousWriteProperties = ConfigSettingsState.WriteHistoryProperties;
    private readonly bool previousWriteFiles = ConfigSettingsState.WriteHistoryFiles;
    private readonly bool previousRunHistory = ConfigSettingsState.RunHistoryEnabled;
    private readonly string previousObjectsFolder = ConfigSettingsState.ObjectsFolder;
    private readonly string userId = Guid.NewGuid().ToString();
    private readonly ConcurrentBag<(string Room, long Tick)> requests = new();
    private readonly List<(string Room, long Tick, ScreepsRoomHistoryDto Data)> roomRows = [];
    private readonly List<(long Tick, ScreepsRoomHistoryDto Data)> userRows = [];
    private readonly List<(long Tick, ScreepsRoomHistoryDto Data)> globalRows = [];
    private readonly List<(string Room, long Tick, long Timestamp, long FileTimestamp)> roomStamps = [];

    public ShardStateManagerTests()
    {
        ConfigSettingsState.WriteHistoryProperties = false;
        ConfigSettingsState.WriteHistoryFiles = false;
        ConfigSettingsState.RunHistoryEnabled = false;
        GameState.Users[userId] = new ScreepsUser { Id = userId, Username = "window-test" };
        RoomDataHelper.SetHistoryFetcher((_, room, tick) =>
        {
            requests.Add((room, tick));
            return Task.FromResult<(JObject?, HttpStatusCode)>((History(tick), HttpStatusCode.OK));
        });
    }

    public void Dispose()
    {
        RoomDataHelper.ResetHistoryFetcher();
        GameState.Users.TryRemove(userId, out _);
        ConfigSettingsState.TicksInFile = previousFile;
        ConfigSettingsState.TicksInObject = previousWindow;
        ConfigSettingsState.PullBackwardsTickAmount = previousPull;
        ConfigSettingsState.WriteHistoryProperties = previousWriteProperties;
        ConfigSettingsState.WriteHistoryFiles = previousWriteFiles;
        ConfigSettingsState.RunHistoryEnabled = previousRunHistory;
        ConfigSettingsState.ObjectsFolder = previousObjectsFolder;
        RunHistoryManager.ResetForTesting();
    }

    private ShardStateManager CreateShard(int file, int window)
    {
        ConfigSettingsState.TicksInFile = file;
        ConfigSettingsState.TicksInObject = window;
        ConfigSettingsState.PullBackwardsTickAmount = file;
        return new ShardStateManager("window-test")
        {
            Rooms = ["W0N0", "W1N0"],
            RoomHistoryWriter = (_, room, tick, timestamp, data, _) =>
            {
                // Windows inside a file are spread back from its timestamp; only the last keeps it.
                Assert.InRange(timestamp, data.TimeStamp - 60_000, data.TimeStamp);
                roomStamps.Add((room, tick, timestamp, data.TimeStamp));
                roomRows.Add((room, tick, data));
                return Task.CompletedTask;
            },
            UserHistoryWriter = (_, username, tick, timestamp, data, _) =>
            {
                Assert.Equal("window-test", username);
                Assert.InRange(timestamp, data.TimeStamp - 60_000, data.TimeStamp);
                userRows.Add((tick, data));
            },
            GlobalHistoryWriter = (_, tick, timestamp, data, _) => globalRows.Add((tick, data)),
            SyncCursorWriter = (_, _) => { }
        };
    }

    [Theory]
    [InlineData(100, 1)]
    [InlineData(100, 10)]
    [InlineData(100, 100)]
    [InlineData(100, 1000)]
    [InlineData(20, 5)]
    [InlineData(20, 20)]
    [InlineData(20, 100)]
    public async Task Sync_EmitsCompleteWindowsAndPreservesRoomUserAndGlobalAverages(int file, int window)
    {
        var shard = CreateShard(file, window);
        var totalTicks = 2 * Math.Max(file, window);
        for (var end = file; end <= totalTicks; end += file)
        {
            shard.Time = end + 500;
            await shard.StartSync();
            Assert.Equal(end / window * 2, roomRows.Count);
            Assert.Equal(end / window, userRows.Count);
            Assert.Equal(end / window, globalRows.Count);
        }

        Assert.Equal(totalTicks / file * 2, requests.Count);
        Assert.Equal(requests.Count, requests.Distinct().Count());
        Assert.Equal(Enumerable.Range(0, totalTicks / file).Select(i => (long)i * file),
            requests.Where(r => r.Room == "W0N0").Select(r => r.Tick).Order());
        Assert.Equal(Enumerable.Range(0, totalTicks / window).Select(i => (long)i * window),
            userRows.Select(r => r.Tick));
        Assert.All(roomRows, row =>
        {
            Assert.Equal(row.Tick + window - 1, row.Data.Tick);
            AssertAverages(row.Data, 1);
        });
        Assert.All(userRows, row => AssertAverages(row.Data, 2));
        Assert.All(globalRows, row => AssertAverages(row.Data, 2));

        await shard.StartSync();
        Assert.Equal(totalTicks / file * 2, requests.Count);
        Assert.Equal(totalTicks / window * 2, roomRows.Count);
    }

    [Fact]
    public async Task Sync_RoomsWaitingForRetriesDoNotBlockOtherRoomsFromStarting()
    {
        var shard = CreateShard(100, 100);
        shard.Rooms = Enumerable.Range(0, 150).Select(i => $"room{i}").ToList();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        RoomDataHelper.SetHistoryFetcher(async (_, _, _) =>
        {
            if (Interlocked.Increment(ref started) == shard.Rooms.Count) allStarted.SetResult();
            await release.Task;
            return (null, HttpStatusCode.InternalServerError);
        });
        shard.Time = 600;
        var sync = shard.StartSync();
        try { await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            release.SetResult();
            await sync;
        }
        Assert.Equal(150, started);
        Assert.Empty(roomRows);
    }

    [Fact]
    public async Task Sync_SubFileWindowsKeepHistoryStateAcrossWindowBoundaries()
    {
        var shard = CreateShard(100, 10);
        RoomDataHelper.SetHistoryFetcher((_, _, tick) =>
        {
            var data = History(tick);
            // The first ten ticks have one creep; the rest retain its deletion.
            data["ticks"]!["10"] = new JObject { ["creep"] = JValue.CreateNull() };
            return Task.FromResult<(JObject?, HttpStatusCode)>((data, HttpStatusCode.OK));
        });
        shard.Time = 600;
        await shard.StartSync();

        Assert.Equal(20, roomRows.Count);
        Assert.All(roomRows.Where(r => r.Tick == 0), row => Assert.Equal(1m, row.Data.Creeps.OwnedCreeps.Count));
        Assert.All(roomRows.Where(r => r.Tick > 0), row => Assert.Equal(0m, row.Data.Creeps.OwnedCreeps.Count));
        Assert.All(roomRows, row => Assert.Equal(1m, row.Data.Structures.Controller.Count));
    }

    [Theory]
    [InlineData(100, 100, 155, 300)]
    [InlineData(100, 1000, 155, 0)]
    public async Task Sync_AlignsInitialLookbackToFileAndWindowBoundaries(int file, int window, int lookback, long firstTick)
    {
        var shard = CreateShard(file, window);
        ConfigSettingsState.PullBackwardsTickAmount = lookback;
        shard.Time = 1000;
        await shard.StartSync();
        Assert.Equal(firstTick, requests.Min(r => r.Tick));
        Assert.All(requests, request => Assert.Equal(0, request.Tick % file));
        Assert.Equal((500 - firstTick) / window * 2, roomRows.Count);
    }

    [Fact]
    public async Task Sync_PersistsTheNextFileAsItsRestartCursor()
    {
        var shard = CreateShard(100, 100);
        var cursors = new List<long>();
        shard.SyncCursorWriter = (_, tick) => cursors.Add(tick);
        shard.Time = 800;

        await shard.StartSync();

        Assert.Equal([300], cursors);
    }

    [Fact]
    public async Task Sync_StampsRowsWithTheTimeTheirTickRan_WhenTheServersClockIsItsOwn()
    {
        ConfigSettingsState.StampWithOwnClock = true;
        try
        {
            var shard = CreateShard(100, 100);
            var stamps = new List<long>();
            shard.RoomHistoryWriter = (_, _, _, timestamp, _, _) => { stamps.Add(timestamp); return Task.CompletedTask; };
            shard.UserHistoryWriter = (_, _, _, timestamp, _, _) => stamps.Add(timestamp);
            shard.GlobalHistoryWriter = (_, _, timestamp, _, _) => stamps.Add(timestamp);
            var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            shard.ObserveServerTime(600);
            await shard.StartSync();
            Assert.Equal(4, stamps.Count);
            Assert.All(stamps, stamp => Assert.InRange(stamp, before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
        finally
        {
            ConfigSettingsState.StampWithOwnClock = false;
        }
    }

    [Theory]
    [InlineData(20, 659, 140)]
    [InlineData(25, 699, 175)]
    [InlineData(100, 400, 0)]
    [InlineData(100, 500, 0)]
    [InlineData(100, 3000000599, 3000000000)]
    public void SyncTime_UsesConfiguredFileSizeAndLongTicks(int file, long time, long expected)
    {
        var shard = CreateShard(file, file);
        shard.Time = time;
        Assert.Equal(expected, shard.GetSyncTime());
    }

    [Fact]
    public async Task Sync_ResumesFromTheDatabaseWhenItIsMoreRecentThanTheCap()
    {
        var shard = CreateShard(100, 100);
        ConfigSettingsState.PullBackwardsTickAmount = 300;
        shard.LastSyncedTickReader = _ => Task.FromResult<long?>(350);
        shard.Time = 1000;
        await shard.StartSync();

        // cap alone would be 500 - 300 = 200; the database's 350 is closer to now and is honoured.
        Assert.Equal(300, requests.Min(r => r.Tick));
    }

    [Fact]
    public async Task Sync_ClampsTheDatabaseToTheCapWhenItIsOlder()
    {
        var shard = CreateShard(100, 100);
        ConfigSettingsState.PullBackwardsTickAmount = 300;
        shard.LastSyncedTickReader = _ => Task.FromResult<long?>(50);
        shard.Time = 1000;
        await shard.StartSync();

        // A tracker down for a long time resumes at the cap, not at whatever ancient tick the
        // database remembers - 350 apart is a rounding error against "down for a month".
        Assert.Equal(200, requests.Min(r => r.Tick));
    }

    [Fact]
    public async Task Sync_FallsBackToTheCapWhenTheDatabaseHasNothing()
    {
        var shard = CreateShard(100, 100);
        ConfigSettingsState.PullBackwardsTickAmount = 300;
        shard.LastSyncedTickReader = _ => Task.FromResult<long?>(null);
        shard.Time = 1000;
        await shard.StartSync();

        Assert.Equal(200, requests.Min(r => r.Tick));
    }

    [Fact]
    public async Task Sync_IgnoresADatabaseTickThatIsNotBeforeTheLiveClock()
    {
        // The perf server reuses the shard name "shard" for every benchmark. A database tick at or
        // after the live clock is data from a different, earlier run under that name, not a resume
        // point for this one - trusting it would park the cursor where the live clock never reaches.
        var shard = CreateShard(100, 100);
        ConfigSettingsState.PullBackwardsTickAmount = 300;
        shard.LastSyncedTickReader = _ => Task.FromResult<long?>(500);
        shard.Time = 1000;
        await shard.StartSync();

        Assert.Equal(200, requests.Min(r => r.Tick));
    }

    [Fact]
    public async Task Sync_ConsultsTheDatabaseOnlyOnTheFirstSyncOfTheProcess()
    {
        var shard = CreateShard(100, 100);
        ConfigSettingsState.PullBackwardsTickAmount = 1000;
        var readerCalls = 0;
        shard.LastSyncedTickReader = _ => { readerCalls++; return Task.FromResult<long?>(150); };

        shard.ObserveServerTime(700);
        await shard.StartSync();
        Assert.Equal(1, readerCalls);
        Assert.Equal(100, requests.Min(r => r.Tick)); // resumed from the database, aligned to 100

        // A world reset also sets LastSyncTime to null, but must not re-consult the database: it
        // means the live clock just moved backwards, so a database tick from before the reset is
        // not a resume point for the world on the other side of it.
        shard.ObserveServerTime(50);
        shard.ObserveServerTime(700);
        await shard.StartSync();

        Assert.Equal(1, readerCalls);
        Assert.Equal(0, requests.Min(r => r.Tick)); // fell back to the plain cap, not the database
    }

    [Fact]
    public async Task TickReset_StartsNewRunAndIngestsTicksAgain()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "UserTrackerTests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempRoot);
        ConfigSettingsState.ObjectsFolder = tempRoot;
        ConfigSettingsState.RunHistoryEnabled = true;
        ConfigSettingsState.RunVersion = "v-test";
        RunHistoryManager.ResetForTesting();

        var runRows = new List<(long Tick, string RunId)>();
        var shard = CreateShard(100, 100);
        shard.Rooms = ["W0N0"];
        shard.RoomHistoryWriter = (_, _, tick, _, _, runId) =>
        {
            runRows.Add((tick, runId));
            return Task.CompletedTask;
        };
        shard.UserHistoryWriter = (_, _, _, _, _, _) => { };
        shard.GlobalHistoryWriter = (_, _, _, _, _) => { };

        shard.ObserveServerTime(700);
        await shard.StartSync();
        var firstRunId = Assert.Single(runRows).RunId;

        Assert.True(shard.ObserveServerTime(50));
        shard.ObserveServerTime(700);
        await shard.StartSync();

        Assert.Equal(2, runRows.Count);
        Assert.Equal(100, runRows[0].Tick);
        Assert.Equal(100, runRows[1].Tick);
        Assert.NotEqual(firstRunId, runRows[1].RunId);
        Assert.All(runRows, row => Assert.False(string.IsNullOrWhiteSpace(row.RunId)));

        Directory.Delete(tempRoot, true);
    }

    private static void AssertAverages(ScreepsRoomHistoryDto data, int rooms)
    {
        Assert.Equal(rooms, data.Structures.Controller.Count);
        Assert.Equal(4m * rooms, data.Structures.Controller.Level);
        Assert.Equal(rooms, data.Creeps.OwnedCreeps.Count);
        Assert.Equal(rooms, data.Creeps.OwnedCreeps.ActionLog.Harvest.Count);
        Assert.Equal(3m * rooms, data.GroundResources["energy"]);
    }

    [Fact]
    public async Task Sync_GivesEachWindowInAFileItsOwnTimestamp()
    {
        // Ten windows used to inherit the single timestamp their file carried, so anything keyed
        // on time saw one of them and silently dropped nine. The spacing is measured from the gap
        // to the previous file rather than assumed: this fake history advances 200ms per tick, so
        // a 100-tick file spans 20s and each of its ten windows 2s.
        var shard = CreateShard(100, 10);

        shard.Time = 600;
        await shard.StartSync();
        shard.Time = 700;
        await shard.StartSync();

        var windows = roomStamps
            .Where(s => s.Room == "W0N0" && s.Tick >= 100 && s.Tick < 200)
            .OrderBy(s => s.Tick)
            .ToList();

        Assert.Equal(10, windows.Count);
        Assert.Equal(10, windows.Select(w => w.Timestamp).Distinct().Count());
        for (var i = 1; i < windows.Count; i++)
        {
            Assert.Equal(2000, windows[i].Timestamp - windows[i - 1].Timestamp);
        }

        // The last window still ends where the file says it ended, which is what leaves the
        // 100/100 profile untouched.
        Assert.Equal(windows[^1].FileTimestamp, windows[^1].Timestamp);
    }

    private JObject History(long tick)
    {
        var snapshot = JObject.Parse("""
        {
            "controller": { "type": "controller", "level": 4 },
            "creep": { "type": "creep", "body": [], "actionLog": { "harvest": { "x": 1, "y": 1 } } },
            "energy": { "type": "energy", "resourceType": "energy", "energy": 3 }
        }
        """);
        snapshot["controller"]!["user"] = userId;
        snapshot["creep"]!["user"] = userId;
        return new JObject
        {
            ["base"] = tick,
            ["timestamp"] = 1700000000000 + tick * 200,
            ["ticks"] = new JObject { [tick.ToString()] = snapshot }
        };
    }
}
