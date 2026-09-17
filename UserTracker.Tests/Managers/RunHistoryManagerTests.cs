using Newtonsoft.Json;
using UserTrackerShared.Managers;
using UserTrackerShared.Models;
using UserTrackerShared.States;

namespace UserTracker.Tests.Managers;

public sealed class RunHistoryManagerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "UserTrackerTests", Guid.NewGuid().ToString());
    private readonly string _previousObjectsFolder = ConfigSettingsState.ObjectsFolder;
    private readonly bool _previousEnabled = ConfigSettingsState.RunHistoryEnabled;
    private readonly string _previousVersion = ConfigSettingsState.RunVersion;
    private readonly bool _previousAutoIncrement = ConfigSettingsState.RunVersionAutoIncrement;
    private readonly string _previousPrefix = ConfigSettingsState.RunVersionPrefix;

    public RunHistoryManagerTests()
    {
        Directory.CreateDirectory(_tempRoot);
        ConfigSettingsState.ObjectsFolder = _tempRoot;
        ConfigSettingsState.RunHistoryEnabled = true;
        ConfigSettingsState.RunVersion = "commit-abc123";
        ConfigSettingsState.RunVersionAutoIncrement = false;
        ConfigSettingsState.RunVersionPrefix = string.Empty;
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
        Assert.Equal(1, first.Run.RunNumber);
        Assert.Equal(2, reset.Run.RunNumber);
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
    public void ObserveTick_AutoIncrementsVersionOnResetAndAcrossRestart()
    {
        ConfigSettingsState.RunVersionAutoIncrement = true;
        ConfigSettingsState.RunVersionPrefix = "pandaserverperf";

        var first = RunHistoryManager.ObserveTick("performanceServer", 500);
        var second = RunHistoryManager.ObserveTick("performanceServer", 5);
        RunHistoryManager.ResetForTesting();
        var restored = RunHistoryManager.ObserveTick("performanceServer", 100);
        var third = RunHistoryManager.ObserveTick("performanceServer", 1);

        Assert.Equal("pandaserverperf-1", first.Run.Version);
        Assert.Equal(1, first.Run.RunNumber);
        Assert.Equal("pandaserverperf-2", second.Run.Version);
        Assert.Equal(2, second.Run.RunNumber);
        Assert.Equal(second.Run.RunId, restored.Run.RunId);
        Assert.Equal("pandaserverperf-2", restored.Run.Version);
        Assert.Equal("pandaserverperf-3", third.Run.Version);
        Assert.Equal(3, third.Run.RunNumber);
    }

    public void Dispose()
    {
        RunHistoryManager.ResetForTesting();
        ConfigSettingsState.ObjectsFolder = _previousObjectsFolder;
        ConfigSettingsState.RunHistoryEnabled = _previousEnabled;
        ConfigSettingsState.RunVersion = _previousVersion;
        ConfigSettingsState.RunVersionAutoIncrement = _previousAutoIncrement;
        ConfigSettingsState.RunVersionPrefix = _previousPrefix;
        Directory.Delete(_tempRoot, true);
    }
}
