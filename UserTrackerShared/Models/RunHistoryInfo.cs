using Newtonsoft.Json;

namespace UserTrackerShared.Models;

public sealed class RunHistoryInfo
{
    [JsonProperty("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonProperty("version")]
    public string Version { get; set; } = string.Empty;

    [JsonProperty("profile")]
    public string Profile { get; set; } = string.Empty;

    [JsonProperty("shard")]
    public string Shard { get; set; } = string.Empty;

    [JsonProperty("startedAtUtc")]
    public DateTime StartedAtUtc { get; set; }

    [JsonProperty("initialObservedTick")]
    public long InitialObservedTick { get; set; }

    [JsonProperty("lastObservedTick")]
    public long LastObservedTick { get; set; }
}

public readonly record struct RunObservation(
    RunHistoryInfo Run,
    bool StartedNewRun,
    bool DetectedReset);
