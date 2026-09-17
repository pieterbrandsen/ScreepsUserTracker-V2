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
            Runs.TryGetValue(shard, out var run);
            run ??= Load(shard);

            // A tick that moves backwards is how a reset announces itself, but a single reading
            // is thin evidence: a stale or cached response from the server API looks identical,
            // and acting on one splits a run in two irrevocably - new id, new version, cursor
            // reset, and no way to merge the halves afterwards. A real reset drops the tick to
            // near zero, so a drop must clear ResetTickThreshold to count.
            var drop = run == null ? 0 : run.LastObservedTick - tick;
            var detectedReset = drop >= Math.Max(1, ConfigSettingsState.RunResetTickThreshold);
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
            return new RunObservation(Clone(run!), startedNewRun, detectedReset);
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
        // Seeded from what is already on disk rather than from the in-memory predecessor alone:
        // if the state file is lost or corrupt, previousRun is null and the count would restart at
        // 1, giving two different runs the same version. The id stays unique either way, but the
        // version is what a comparison dashboard labels a series with.
        var highestKnown = Math.Max(previousRun?.RunNumber ?? 0, HighestRunNumberOnDisk());
        var runNumber = checked(highestKnown + 1);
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
            RunId = BuildRunId(now, suffix),
            Version = version,
            RunNumber = runNumber,
            Shard = shard,
            StartedAtUtc = now,
            InitialObservedTick = tick,
            LastObservedTick = tick
        };
    }

    /// <summary>
    /// A run id meant to be read: HHmm then MMddyyyy, so 10:03 on 17 September 2026 is
    /// 100309172026. Two runs inside one minute would otherwise share an id and silently merge
    /// in every query, so a collision falls back to seconds, and then to a random suffix. Note
    /// this orders lexicographically by time-of-day, not by date - sort runs by StartedAtUtc.
    /// </summary>
    internal static string BuildRunId(DateTime now, string suffix)
    {
        var byMinute = $"{now:HHmm}{now:MMddyyyy}";
        if (!RunIdTaken(byMinute)) return byMinute;

        var bySecond = $"{now:HHmmss}{now:MMddyyyy}";
        return RunIdTaken(bySecond) ? $"{bySecond}-{suffix}" : bySecond;
    }

    private static bool RunIdTaken(string runId)
    {
        try
        {
            return Directory.Exists(Path.Combine(GetRunsDirectory(), Sanitize(runId)));
        }
        catch
        {
            // If the directory cannot be read we cannot prove the id is free, so assume it is not.
            return true;
        }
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

    /// <summary>
    /// The highest run number any run directory records, so a lost state file cannot make the
    /// numbering repeat itself. Returns 0 when nothing is readable - the caller then starts at 1,
    /// which is the old behaviour and the best available.
    /// </summary>
    private static long HighestRunNumberOnDisk()
    {
        try
        {
            var runsDirectory = GetRunsDirectory();
            if (!Directory.Exists(runsDirectory)) return 0;

            long highest = 0;
            foreach (var manifest in Directory.EnumerateFiles(runsDirectory, "run.json", SearchOption.AllDirectories))
            {
                try
                {
                    var stored = JsonConvert.DeserializeObject<RunHistoryInfo>(File.ReadAllText(manifest));
                    if (stored != null && stored.RunNumber > highest) highest = stored.RunNumber;
                }
                catch
                {
                    // One unreadable manifest must not stop the scan; the rest still bound the number.
                }
            }

            return highest;
        }
        catch
        {
            return 0;
        }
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
