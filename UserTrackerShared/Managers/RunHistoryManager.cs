using System.Collections.Concurrent;
using Newtonsoft.Json;
using UserTrackerShared.Models;
using UserTrackerShared.States;

namespace UserTrackerShared.Managers;

public static class RunHistoryManager
{
    private static readonly ConcurrentDictionary<string, RunHistoryInfo> Runs = new(StringComparer.Ordinal);
    private static readonly object StateLock = new();

    internal static Func<DateTime> UtcNowProvider { get; set; } = () => DateTime.UtcNow;

    public static RunObservation ObserveTick(string shard, long tick)
    {
        if (!ConfigSettingsState.RunHistoryEnabled)
        {
            return new RunObservation(new RunHistoryInfo { Shard = shard, LastObservedTick = tick }, false, false);
        }

        lock (StateLock)
        {
            var hadRun = Runs.TryGetValue(shard, out var run);
            run ??= Load(shard);
            hadRun |= run != null;

            var detectedReset = run != null && tick < run.LastObservedTick;
            var startedNewRun = run == null || detectedReset;
            if (startedNewRun)
            {
                run = Create(shard, tick, run);
            }
            else
            {
                run!.LastObservedTick = tick;
            }

            Runs[shard] = run!;
            Persist(run!);
            return new RunObservation(Clone(run!), startedNewRun, detectedReset && hadRun);
        }
    }

    public static RunHistoryInfo GetCurrent(string shard)
    {
        if (!ConfigSettingsState.RunHistoryEnabled)
        {
            return new RunHistoryInfo { Shard = shard };
        }

        lock (StateLock)
        {
            if (Runs.TryGetValue(shard, out var run)) return Clone(run);
            run = Load(shard);
            if (run == null) return new RunHistoryInfo { Shard = shard };
            Runs[shard] = run;
            return Clone(run);
        }
    }

    private static RunHistoryInfo Create(string shard, long tick, RunHistoryInfo? previousRun)
    {
        var now = DateTime.SpecifyKind(UtcNowProvider(), DateTimeKind.Utc);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var runNumber = checked((previousRun?.RunNumber ?? 0) + 1);
        var version = ConfigSettingsState.RunVersion;
        if (ConfigSettingsState.RunVersionAutoIncrement)
        {
            var prefix = ConfigSettingsState.RunVersionPrefix;
            if (string.IsNullOrWhiteSpace(prefix)) prefix = ConfigSettingsState.RunVersion;
            if (string.IsNullOrWhiteSpace(prefix)) prefix = ConfigSettingsState.ServerName;
            if (string.IsNullOrWhiteSpace(prefix)) prefix = "run";
            version = $"{prefix}-{runNumber}";
        }

        return new RunHistoryInfo
        {
            RunId = $"run-{now:yyyyMMddTHHmmssfffZ}-{suffix}",
            Version = version,
            RunNumber = runNumber,
            Shard = shard,
            StartedAtUtc = now,
            InitialObservedTick = tick,
            LastObservedTick = tick
        };
    }

    private static RunHistoryInfo? Load(string shard)
    {
        var statePath = GetStatePath(shard);
        if (!File.Exists(statePath)) return null;

        try
        {
            return JsonConvert.DeserializeObject<RunHistoryInfo>(File.ReadAllText(statePath));
        }
        catch
        {
            // A corrupt state file must not prevent collection. A new run will be created.
            return null;
        }
    }

    private static void Persist(RunHistoryInfo run)
    {
        var statePath = GetStatePath(run.Shard);
        var runDirectory = Path.Combine(GetRunsDirectory(), Sanitize(run.RunId));
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        Directory.CreateDirectory(runDirectory);

        var json = JsonConvert.SerializeObject(run, Formatting.Indented);
        File.WriteAllText(statePath, json);
        File.WriteAllText(Path.Combine(runDirectory, "run.json"), json);
    }

    private static string GetRunsDirectory() => Path.Combine(ConfigSettingsState.ObjectsFolder, "Runs");

    private static string GetStatePath(string shard) =>
        Path.Combine(GetRunsDirectory(), ".state", $"{Sanitize(shard)}.json");

    internal static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        return string.Concat(value.Select(character => invalid.Contains(character) || character is '/' or '\\' ? '_' : character));
    }

    private static RunHistoryInfo Clone(RunHistoryInfo run) => new()
    {
        RunId = run.RunId,
        Version = run.Version,
        RunNumber = run.RunNumber,
        Shard = run.Shard,
        StartedAtUtc = run.StartedAtUtc,
        InitialObservedTick = run.InitialObservedTick,
        LastObservedTick = run.LastObservedTick
    };

    internal static void ResetForTesting()
    {
        lock (StateLock)
        {
            Runs.Clear();
            UtcNowProvider = () => DateTime.UtcNow;
        }
    }
}
