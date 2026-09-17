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
                run = Create(shard, tick);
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

    private static RunHistoryInfo Create(string shard, long tick)
    {
        var now = DateTime.SpecifyKind(UtcNowProvider(), DateTimeKind.Utc);
        var suffix = Guid.NewGuid().ToString("N")[..8];

        return new RunHistoryInfo
        {
            RunId = BuildRunId(now, suffix),
            Version = ResolveVersion(),
            Shard = shard,
            StartedAtUtc = now,
            InitialObservedTick = tick,
            LastObservedTick = tick
        };
    }

    /// <summary>
    /// Which bot produced this run - the one question the id cannot answer, since two runs of the
    /// same build share a version and one build spans many runs. Read from a file when one is
    /// configured, so a benchmark can name the build it is about to run without the tracker being
    /// rebuilt for it.
    /// </summary>
    private static string ResolveVersion()
    {
        var path = ConfigSettingsState.RunVersionFile;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                if (File.Exists(path))
                {
                    var fromFile = File.ReadAllText(path).Trim();
                    if (fromFile.Length > 0) return fromFile;
                }
            }
            catch
            {
                // An unreadable file must not stop a run starting; the configured value stands in.
            }
        }

        return ConfigSettingsState.RunVersion;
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
