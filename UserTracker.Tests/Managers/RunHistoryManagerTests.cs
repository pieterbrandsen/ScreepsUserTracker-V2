using Newtonsoft.Json;
using UserTrackerShared.Managers;
using UserTrackerShared.Models;
using UserTrackerShared.States;

namespace UserTracker.Tests.Managers;

public sealed class RunHistoryManagerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "UserTrackerTests", Guid.NewGuid().ToString());
    private readonly string _previousObjectsFolder = ConfigSettingsState.ObjectsFolder;
    private readonly int _previousResetThreshold = ConfigSettingsState.RunResetTickThreshold;
    private readonly bool _previousEnabled = ConfigSettingsState.RunHistoryEnabled;
    private readonly string _previousVersion = ConfigSettingsState.RunVersion;
    private readonly string _previousProfileFile = ConfigSettingsState.RunProfileFile;
    private string ProfileFile => Path.Combine(_tempRoot, "run-profile.txt");

    public RunHistoryManagerTests()
    {
        Directory.CreateDirectory(_tempRoot);
        ConfigSettingsState.ObjectsFolder = _tempRoot;
        ConfigSettingsState.RunHistoryEnabled = true;
        // Production reads this from config; a test process has to say what it means by a reset.
        ConfigSettingsState.RunResetTickThreshold = 100;
        ConfigSettingsState.RunHistoryKeep = 0;
        ConfigSettingsState.RunVersion = "commit-abc123";
        ConfigSettingsState.RunProfileFile = ProfileFile;
        RunHistoryManager.ResetForTesting();
        RunHistoryManager.UtcNowProvider = () => new DateTime(2026, 9, 17, 12, 34, 56, DateTimeKind.Utc);
    }

    [Fact]
    public void ObserveTick_ReusesRunUntilTickMovesBackwards()
    {
        var first = RunHistoryManager.ObserveTick("performanceServer", 500);
        var second = RunHistoryManager.ObserveTick("performanceServer", 900);
        var reset = RunHistoryManager.ObserveTick("performanceServer", 5);

        Assert.True(first.StartedNewRun);
        Assert.False(first.DetectedReset);
        Assert.False(second.StartedNewRun);
        Assert.Equal(first.Run.RunId, second.Run.RunId);
        Assert.True(reset.StartedNewRun);
        Assert.True(reset.DetectedReset);
        Assert.NotEqual(first.Run.RunId, reset.Run.RunId);
        Assert.Equal("commit-abc123", reset.Run.Version);
    }

    [Fact]
    public void ObserveTick_PersistsStateAndManifest()
    {
        var observation = RunHistoryManager.ObserveTick("performanceServer", 123);
        var statePath = Path.Combine(_tempRoot, "Runs", ".state", "performanceServer.json");
        var manifestPath = Path.Combine(_tempRoot, "Runs", observation.Run.RunId, "run.json");

        Assert.True(File.Exists(statePath));
        Assert.True(File.Exists(manifestPath));
        var manifest = JsonConvert.DeserializeObject<RunHistoryInfo>(File.ReadAllText(manifestPath));
        Assert.NotNull(manifest);
        Assert.Equal(observation.Run.RunId, manifest.RunId);
        Assert.Equal(123, manifest.LastObservedTick);
    }

    [Fact]
    public void ObserveTick_RestoresPersistedRunAfterTrackerRestart()
    {
        var first = RunHistoryManager.ObserveTick("performanceServer", 123);
        RunHistoryManager.ResetForTesting();

        var restored = RunHistoryManager.ObserveTick("performanceServer", 200);

        Assert.False(restored.StartedNewRun);
        Assert.Equal(first.Run.RunId, restored.Run.RunId);
        Assert.Equal(200, restored.Run.LastObservedTick);
    }

    [Fact]
    public void ObserveTick_TagsTheRunWithTheProfileTheRunnerWrote()
    {
        File.WriteAllText(ProfileFile, "m4-economy-stage\n");

        var started = RunHistoryManager.ObserveTick("performanceServer", 10);

        Assert.Equal("m4-economy-stage", started.Run.Profile);
        Assert.Equal("m4-economy-stage", RunHistoryManager.GetCurrent("performanceServer").Profile);
        var manifest = JsonConvert.DeserializeObject<RunHistoryInfo>(
            File.ReadAllText(Path.Combine(_tempRoot, "Runs", started.Run.RunId, "run.json")));
        Assert.Equal("m4-economy-stage", manifest!.Profile);
    }

    [Fact]
    public void ObserveTick_LeavesTheRunUnlabelledWithoutAUsableProfileFile()
    {
        var missing = RunHistoryManager.ObserveTick("performanceServer", 10);
        Assert.Equal(string.Empty, missing.Run.Profile);

        File.WriteAllText(ProfileFile, "  \n");
        RunHistoryManager.ResetForTesting();
        Directory.Delete(Path.Combine(_tempRoot, "Runs"), true);
        var empty = RunHistoryManager.ObserveTick("performanceServer", 10);
        Assert.Equal(string.Empty, empty.Run.Profile);

        ConfigSettingsState.RunProfileFile = string.Empty;
        RunHistoryManager.ResetForTesting();
        Directory.Delete(Path.Combine(_tempRoot, "Runs"), true);
        Assert.Equal(string.Empty, RunHistoryManager.ObserveTick("performanceServer", 10).Run.Profile);
    }

    [Fact]
    public void ObserveTick_ReadsTheProfileWhenARunBeginsNotWhenItIsObserved()
    {
        File.WriteAllText(ProfileFile, "first-lane");
        var first = RunHistoryManager.ObserveTick("performanceServer", 500);

        File.WriteAllText(ProfileFile, "second-lane");
        var sameRun = RunHistoryManager.ObserveTick("performanceServer", 900);
        var nextRun = RunHistoryManager.ObserveTick("performanceServer", 5);

        Assert.Equal("first-lane", sameRun.Run.Profile);
        Assert.Equal(first.Run.RunId, sameRun.Run.RunId);
        Assert.True(nextRun.StartedNewRun);
        Assert.Equal("second-lane", nextRun.Run.Profile);
    }

    [Fact]
    public void ObserveTick_KeepsTheProfileAcrossATrackerRestart()
    {
        File.WriteAllText(ProfileFile, "m4-economy-stage");
        RunHistoryManager.ObserveTick("performanceServer", 123);
        RunHistoryManager.ResetForTesting();
        File.Delete(ProfileFile);

        var restored = RunHistoryManager.ObserveTick("performanceServer", 200);

        Assert.False(restored.StartedNewRun);
        Assert.Equal("m4-economy-stage", restored.Run.Profile);
    }

    public void Dispose()
    {
        RunHistoryManager.ResetForTesting();
        ConfigSettingsState.ObjectsFolder = _previousObjectsFolder;
        ConfigSettingsState.RunHistoryEnabled = _previousEnabled;
        ConfigSettingsState.RunResetTickThreshold = _previousResetThreshold;
        ConfigSettingsState.RunVersion = _previousVersion;
        ConfigSettingsState.RunProfileFile = _previousProfileFile;
        Directory.Delete(_tempRoot, true);
    }

    [Fact]
    public void ObserveTick_IgnoresASmallBackwardsReading()
    {
        // A stale or cached response from the server API is behind by a few ticks and looks exactly
        // like a reset. Acting on one splits a run irrevocably - new id, new version, cursor reset -
        // so a drop has to clear RUN_RESET_TICK_THRESHOLD before it counts.
        var first = RunHistoryManager.ObserveTick("performanceServer", 5000);
        var blip = RunHistoryManager.ObserveTick("performanceServer", 4980);

        Assert.False(blip.StartedNewRun);
        Assert.False(blip.DetectedReset);
        Assert.Equal(first.Run.RunId, blip.Run.RunId);
    }

    [Fact]
    public void ObserveTick_StillCatchesARealReset()
    {
        var first = RunHistoryManager.ObserveTick("performanceServer", 20000);
        var reset = RunHistoryManager.ObserveTick("performanceServer", 40);

        Assert.True(reset.StartedNewRun);
        Assert.True(reset.DetectedReset);
        Assert.NotEqual(first.Run.RunId, reset.Run.RunId);
    }

    [Fact]
    public void ObserveTick_GivesARunIdThatReadsAsTimeThenDate()
    {
        // 10:03 on 17 September 2026 -> 100309172026. The id is read by people first: in a Grafana
        // legend, in a directory listing, in a manifest.
        RunHistoryManager.UtcNowProvider = () => new DateTime(2026, 9, 17, 10, 3, 45, DateTimeKind.Utc);

        var run = RunHistoryManager.ObserveTick("performanceServer", 100);

        Assert.Equal("100309172026", run.Run.RunId);
    }

    [Fact]
    public void ObserveTick_DoesNotReuseAnIdForTwoRunsInTheSameMinute()
    {
        // Two runs sharing an id would merge in every query that groups by it, which is worse than
        // an ugly id. Seconds disambiguate.
        RunHistoryManager.UtcNowProvider = () => new DateTime(2026, 9, 17, 10, 3, 45, DateTimeKind.Utc);
        var first = RunHistoryManager.ObserveTick("performanceServer", 5000);
        var second = RunHistoryManager.ObserveTick("performanceServer", 10);

        Assert.Equal("100309172026", first.Run.RunId);
        Assert.Equal("10034509172026", second.Run.RunId);
        Assert.NotEqual(first.Run.RunId, second.Run.RunId);
    }

    [Fact]
    public void ObserveTick_KeepsOnlyTheNewestRunDirectories()
    {
        // Per-tick snapshots are not small - one overnight run reached 816 MB - and nothing else
        // deletes them. The newest few stay; the rest go when a new run starts.
        ConfigSettingsState.RunHistoryKeep = 3;

        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            RunHistoryManager.UtcNowProvider = () => new DateTime(2026, 9, 18, 10, i, 0, DateTimeKind.Utc);
            RunHistoryManager.ObserveTick("performanceServer", 10_000);
            var started = RunHistoryManager.ObserveTick("performanceServer", 1);
            ids.Add(started.Run.RunId);
        }

        var runsDirectory = Path.Combine(ConfigSettingsState.ObjectsFolder, "Runs");
        var remaining = Directory.EnumerateDirectories(runsDirectory)
            .Select(Path.GetFileName)
            .Where(name => name != null && !name.StartsWith('.'))
            .ToList();

        Assert.Equal(3, remaining.Count);
        Assert.Contains(ids[^1], remaining);
        Assert.DoesNotContain(ids[0], remaining);
    }

    [Fact]
    public void ObserveTick_KeepsEverythingWhenRetentionIsZero()
    {
        ConfigSettingsState.RunHistoryKeep = 0;

        for (var i = 0; i < 4; i++)
        {
            RunHistoryManager.UtcNowProvider = () => new DateTime(2026, 9, 18, 11, i, 0, DateTimeKind.Utc);
            RunHistoryManager.ObserveTick("performanceServer", 10_000);
            RunHistoryManager.ObserveTick("performanceServer", 1);
        }

        var runsDirectory = Path.Combine(ConfigSettingsState.ObjectsFolder, "Runs");
        var remaining = Directory.EnumerateDirectories(runsDirectory)
            .Select(Path.GetFileName)
            .Count(name => name != null && !name.StartsWith('.'));

        Assert.True(remaining >= 4, $"expected every run kept, found {remaining}");
    }
}
