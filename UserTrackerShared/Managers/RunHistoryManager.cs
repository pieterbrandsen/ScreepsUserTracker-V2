using System.Collections.Concurrent;
using Newtonsoft.Json;
using UserTrackerShared.Models;
using UserTrackerShared.States;

namespace UserTrackerShared.Managers;

public static class RunHistoryManager
{
    private static readonly Serilog.ILogger _logger = UserTrackerShared.Helpers.Logger.GetLogger(UserTrackerShared.Helpers.LogCategory.Shard);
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
            if (startedNewRun) PruneOldRuns(run!.RunId);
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
            Profile = ResolveProfile(),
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
    /// Which benchmark lane this run is, read from the file the runner writes beside the version.
    /// Unlike the version there is no configured fallback: a run the runner did not label has no
    /// profile, and a profile left from an earlier launch is the runner's to clear.
    /// </summary>
    private static string ResolveProfile()
    {
        var path = ConfigSettingsState.RunProfileFile;
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;

        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        }
        catch
        {
            // An unreadable file must not stop a run starting; the run is simply unlabelled.
            return string.Empty;
        }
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

    /// <summary>
    /// Keeps the newest runs on disk and deletes the rest.
    ///
    /// <para>
    /// Each run writes per-tick room snapshots under its own directory when WRITE_HISTORY_FILES is
    /// on, and they are not small: a 20 000-tick run is a few megabytes, an overnight one reached
    /// 816 MB. Nothing was ever deleting them. The newest <see cref="ConfigSettingsState.RunHistoryKeep"/>
    /// runs stay, which is the practical version of "keep the ones nobody has copied yet" - a run
    /// worth keeping is a recent one, and anything older has either been fetched or was not wanted.
    /// </para>
    /// <para>
    /// Ordered by the run's own recorded start rather than by directory timestamps or by name: ids
    /// read HHmm then MMddyyyy, which sorts by time of day rather than by date.
    /// </para>
    /// </summary>
    private static void PruneOldRuns(string keepRunId)
    {
        var keep = ConfigSettingsState.RunHistoryKeep;
        if (keep <= 0) return;

        try
        {
            var runsDirectory = GetRunsDirectory();
            if (!Directory.Exists(runsDirectory)) return;

            var runs = new List<(string Path, DateTime StartedAt)>();
            foreach (var directory in Directory.EnumerateDirectories(runsDirectory))
            {
                var name = Path.GetFileName(directory);
                if (name.StartsWith('.') || name == Sanitize(keepRunId)) continue;

                var startedAt = Directory.GetCreationTimeUtc(directory);
                try
                {
                    var manifest = Path.Combine(directory, "run.json");
                    if (File.Exists(manifest))
                    {
                        var stored = JsonConvert.DeserializeObject<RunHistoryInfo>(File.ReadAllText(manifest));
                        if (stored != null && stored.StartedAtUtc != default) startedAt = stored.StartedAtUtc;
                    }
                }
                catch
                {
                    // An unreadable manifest still has a directory timestamp to order by.
                }

                runs.Add((directory, startedAt));
            }

            // keep - 1, because the run being created is kept regardless and counts towards it.
            foreach (var stale in runs.OrderByDescending(run => run.StartedAt).Skip(Math.Max(0, keep - 1)))
            {
                try
                {
                    Directory.Delete(stale.Path, recursive: true);
                    _logger.Information("Removed old run directory {Path}", stale.Path);
                }
                catch (Exception exception)
                {
                    _logger.Warning(exception, "Could not remove old run directory {Path}", stale.Path);
                }
            }
        }
        catch (Exception exception)
        {
            _logger.Warning(exception, "Could not prune old run directories");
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
        Profile = run.Profile,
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
