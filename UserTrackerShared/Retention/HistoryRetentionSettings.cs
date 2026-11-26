using System.Collections.Specialized;
using System.Globalization;
using UserTrackerShared.Helpers;

namespace UserTrackerShared.Retention;

/// <summary>
/// One rollup tier: rows averaged over <see cref="Period"/>, kept for <see cref="RetentionDays"/>
/// days (0 = forever). Tiers are ordered by period and each one is built from the tier before it,
/// so a tier's source must still exist when the tier is computed.
/// </summary>
public sealed record RollupTier(string Name, TimeSpan Period, int RetentionDays)
{
    public bool KeepsForever => RetentionDays == 0;
}

/// <summary>
/// Settings for <see cref="HistoryRetentionManager"/>. Everything is optional so existing config
/// files keep working; the job is off unless HISTORY_RETENTION_ENABLED is set, and it never
/// deletes anything unless HISTORY_RETENTION_DROP_ENABLED is set as well.
/// </summary>
public sealed class HistoryRetentionSettings
{
    public bool Enabled { get; init; }

    /// <summary>Delete partitions past retention. Off means the job only rolls up and logs what it would drop.</summary>
    public bool DropEnabled { get; init; }

    /// <summary>Table suffixes, resolved as {SERVER_NAME}_{suffix}.</summary>
    public IReadOnlyList<string> Tables { get; init; } = new[] { "room_history", "user_history" };

    /// <summary>Days the raw rows are kept once their rollups are verified.</summary>
    public int RawRetentionDays { get; init; } = 14;

    public IReadOnlyList<RollupTier> Tiers { get; init; } = ParseTiers(DefaultTiers);

    /// <summary>A day is rolled up only once it ended at least this long ago, so late rows can land first.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromHours(6);

    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>Hours of source rows per INSERT ... SELECT; bounds the memory and time of one statement.</summary>
    public int ChunkHours { get; init; } = 6;

    /// <summary>Days each tier may advance per cycle. While behind, cycles run back to back.</summary>
    public int DaysPerCycle { get; init; } = 1;

    public const string DefaultTiers = "1h:180,6h:365,1d:0";

    public static HistoryRetentionSettings FromAppSettings(NameValueCollection settings)
    {
        var reader = new AppSettingsReader(settings);
        var result = new HistoryRetentionSettings
        {
            Enabled = reader.GetBool("HISTORY_RETENTION_ENABLED", false),
            DropEnabled = reader.GetBool("HISTORY_RETENTION_DROP_ENABLED", false),
            Tables = reader.GetString("HISTORY_RETENTION_TABLES", "room_history,user_history")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            RawRetentionDays = reader.GetInt("HISTORY_RETENTION_RAW_DAYS", 14),
            Tiers = ParseTiers(reader.GetString("HISTORY_RETENTION_TIERS", DefaultTiers)),
            Settle = TimeSpan.FromHours(reader.GetInt("HISTORY_RETENTION_SETTLE_HOURS", 6)),
            Interval = TimeSpan.FromMinutes(reader.GetInt("HISTORY_RETENTION_INTERVAL_MINUTES", 60)),
            ChunkHours = reader.GetInt("HISTORY_RETENTION_CHUNK_HOURS", 6),
            DaysPerCycle = reader.GetInt("HISTORY_RETENTION_DAYS_PER_CYCLE", 1),
        };
        result.Validate();
        return result;
    }

    /// <summary>Parses "1h:180,6h:365,1d:0" - period, then retention in days (0 = forever).</summary>
    public static IReadOnlyList<RollupTier> ParseTiers(string value)
    {
        var tiers = new List<RollupTier>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pieces = part.Split(':');
            if (pieces.Length != 2 || !int.TryParse(pieces[1], NumberStyles.None, CultureInfo.InvariantCulture, out var days))
            {
                throw new ArgumentException($"Invalid rollup tier '{part}' (expected e.g. 1h:180).");
            }

            tiers.Add(new RollupTier(pieces[0].ToLowerInvariant(), ParsePeriod(pieces[0]), days));
        }

        return tiers;
    }

    private static TimeSpan ParsePeriod(string value)
    {
        if (value.Length >= 2 && int.TryParse(value[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var amount) && amount > 0)
        {
            switch (char.ToLowerInvariant(value[^1]))
            {
                case 'h': return TimeSpan.FromHours(amount);
                case 'd': return TimeSpan.FromDays(amount);
            }
        }

        throw new ArgumentException($"Invalid rollup period '{value}' (expected e.g. 1h, 6h, 1d).");
    }

    /// <summary>
    /// The rules that make day-at-a-time processing and partition drops safe: every period divides
    /// a day, tiers get coarser, every tier outlives the one it is built from (so a tier is never
    /// dropped before the next one has read it), and the last tier is kept forever.
    /// </summary>
    public void Validate()
    {
        if (Tiers.Count == 0) throw new ArgumentException("At least one rollup tier is required.");
        if (RawRetentionDays <= 0) throw new ArgumentException("HISTORY_RETENTION_RAW_DAYS must be positive.");
        if (ChunkHours <= 0 || 24 % ChunkHours != 0) throw new ArgumentException("HISTORY_RETENTION_CHUNK_HOURS must divide 24.");
        if (!Tiers[^1].KeepsForever) throw new ArgumentException("The last rollup tier must be kept forever (retention 0).");

        var previousPeriod = TimeSpan.Zero;
        var previousRetention = RawRetentionDays;
        foreach (var tier in Tiers)
        {
            if (tier.Period > TimeSpan.FromDays(1) || TimeSpan.FromDays(1).Ticks % tier.Period.Ticks != 0)
                throw new ArgumentException($"Rollup period {tier.Name} must divide one day.");
            if (tier.Period <= previousPeriod)
                throw new ArgumentException($"Rollup tier {tier.Name} must be coarser than the tier before it.");
            if (!tier.KeepsForever && tier.RetentionDays <= previousRetention)
                throw new ArgumentException($"Rollup tier {tier.Name} must be kept longer than the tier it is built from.");
            if (tier.Name.Any(c => !char.IsLetterOrDigit(c)))
                throw new ArgumentException($"Rollup tier name {tier.Name} must be alphanumeric.");
            previousPeriod = tier.Period;
            previousRetention = tier.KeepsForever ? int.MaxValue : tier.RetentionDays;
        }
    }
}
