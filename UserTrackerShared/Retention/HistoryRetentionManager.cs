using System.Configuration;
using System.Globalization;
using Newtonsoft.Json.Linq;
using UserTrackerShared.Helpers;
using UserTrackerShared.States;

namespace UserTrackerShared.Retention;

/// <summary>
/// Keeps history tables small without losing rooms or columns: older rows are averaged into
/// coarser tiers ({table}_1h, {table}_6h, {table}_1d by default) and a day of a tier is dropped
/// only after the next tier has been verified to account for every one of its rows.
///
/// Every tier is computed from the raw rows, never from another tier. Values are null per column
/// (a window can lack creeps but still have a controller, and a column added later is null on all
/// older rows), so an average of averages weighted by row count is not the raw average; one taken
/// straight from the raw rows is exact. Raw rows are therefore dropped only once every tier holds
/// the day, and after that a tier's rows never change again.
///
/// Work is done a UTC day at a time, oldest first, so a backlog shrinks the disk from the first
/// cycle: roll a day up, verify it, drop it. Every rollup is an INSERT ... SELECT into a DEDUP
/// table, so recomputing a day overwrites rather than duplicates, and progress lost on a crash is
/// just recomputed.
/// </summary>
public sealed class HistoryRetentionManager
{
    private static readonly Serilog.ILogger _defaultLogger = Logger.GetLogger(LogCategory.General);

    private readonly IQuestDbSql _db;
    private readonly HistoryRetentionSettings _settings;
    private readonly string _serverName;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Serilog.ILogger _logger;
    private readonly Dictionary<string, DateTime> _doneUntil = new(StringComparer.Ordinal);
    private bool _stateLoaded;

    /// <summary>How long a rollup may wait for QuestDB to apply its WAL before the cycle gives up.</summary>
    public TimeSpan WalApplyTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public HistoryRetentionManager(
        IQuestDbSql db,
        HistoryRetentionSettings settings,
        string serverName,
        Func<DateTime>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Serilog.ILogger? logger = null)
    {
        settings.Validate();
        _db = db;
        _settings = settings;
        _serverName = serverName;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _delay = delay ?? Task.Delay;
        _logger = logger ?? _defaultLogger;
    }

    public string StateTable => $"{_serverName}_rollup_state";

    /// <summary>Starts the job in the background when HISTORY_RETENTION_ENABLED is set for a QuestDB tracker.</summary>
    public static void StartIfEnabled(CancellationToken token)
    {
        var settings = HistoryRetentionSettings.FromAppSettings(ConfigurationManager.AppSettings);
        if (!settings.Enabled) return;
        if (!ConfigSettingsState.QuestDbEnabled || string.IsNullOrEmpty(ConfigSettingsState.ServerName))
        {
            _defaultLogger.Warning("History retention is enabled but QuestDB or SERVER_NAME is not configured; not starting it");
            return;
        }

        var db = new QuestDbHttpSql(
            ConfigSettingsState.QuestDbHost,
            ConfigSettingsState.QuestDbPort,
            ConfigSettingsState.QuestDbUser,
            ConfigSettingsState.QuestDbPassword,
            TimeSpan.FromMinutes(10));
        var manager = new HistoryRetentionManager(db, settings, ConfigSettingsState.ServerName);
        _defaultLogger.Information(
            "History retention started for {Server}: tables {Tables}, raw {RawDays}d, tiers {Tiers}, drop {Drop}",
            ConfigSettingsState.ServerName, string.Join(",", settings.Tables), settings.RawRetentionDays,
            string.Join(",", settings.Tiers.Select(t => $"{t.Name}:{(t.KeepsForever ? "forever" : t.RetentionDays + "d")}")),
            settings.DropEnabled ? "enabled" : "dry-run");
        _ = Task.Run(() => manager.RunAsync(token), token);
    }

    public async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var behind = false;
            try
            {
                behind = await RunCycleAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "History retention cycle failed; it will be retried at the next interval");
            }

            try
            {
                // Catching up back to back is only safe when drops are on: in dry-run every
                // rolled-up day adds rollup rows and frees nothing, so a backlog must go slowly.
                var catchUp = behind && _settings.DropEnabled;
                await _delay(catchUp ? TimeSpan.FromSeconds(5) : _settings.Interval, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass over every table. Returns true while a tier still has days to catch up on.</summary>
    public async Task<bool> RunCycleAsync(CancellationToken token)
    {
        await LoadStateAsync(token);
        var behind = false;
        foreach (var suffix in _settings.Tables)
        {
            behind |= await ProcessTableAsync($"{_serverName}_{suffix}", token);
        }

        return behind;
    }

    private sealed record Level(string Table, bool IsRaw, RollupTier? Tier, int RetentionDays);

    private async Task<bool> ProcessTableAsync(string raw, CancellationToken token)
    {
        if (!await TableExistsAsync(raw, token)) return false;

        var rawColumns = await ReadColumnsAsync(raw, token);
        var levels = new List<Level> { new(raw, true, null, _settings.RawRetentionDays) };
        levels.AddRange(_settings.Tiers.Select(t => new Level($"{raw}_{t.Name}", false, t, t.RetentionDays)));

        for (var i = 1; i < levels.Count; i++)
        {
            await EnsureRollupTableAsync(levels[i], rawColumns, token);
        }

        var now = _utcNow();
        var behind = false;
        for (var i = 1; i < levels.Count; i++)
        {
            behind |= await RollForwardAsync(levels[0], levels[i], now, token);
        }

        for (var i = 0; i < levels.Count - 1; i++)
        {
            await DropExpiredAsync(levels, i, now, token);
        }

        return behind;
    }

    /// <summary>
    /// Advances <paramref name="target"/> by whole days, up to the last raw day that ended at
    /// least the settle time ago.
    /// </summary>
    private async Task<bool> RollForwardAsync(Level raw, Level target, DateTime now, CancellationToken token)
    {
        var rawComplete = FloorDay(now - _settings.Settle);
        if (!_doneUntil.TryGetValue(target.Table, out var done))
        {
            var first = await MinTimestampAsync(raw.Table, token);
            if (first == null) return false;
            done = FloorDay(first.Value);
        }

        var days = 0;
        while (done < rawComplete && days < _settings.DaysPerCycle)
        {
            await RollupDayAsync(raw, target, done, token);
            done = done.AddDays(1);
            days++;
            await SaveStateAsync(target.Table, done, token);
        }

        return done < rawComplete;
    }

    private async Task RollupDayAsync(Level source, Level target, DateTime day, CancellationToken token)
    {
        if (!source.IsRaw) throw new InvalidOperationException("Tiers are computed from the raw table only");
        var tier = target.Tier!;
        var sourceColumns = await ReadColumnsAsync(source.Table, token);
        var targetColumns = await ReadColumnsAsync(target.Table, token);
        var missingKeys = targetColumns.Keys.Except(sourceColumns.Keys).ToList();
        if (missingKeys.Count > 0)
        {
            throw new InvalidOperationException($"{source.Table} lacks the key columns {string.Join(",", missingKeys)} that {target.Table} groups by");
        }

        var columns = new HistoryColumns(
            targetColumns.Keys,
            sourceColumns.TickColumn,
            sourceColumns.Values.Intersect(targetColumns.Values).ToList());

        var chunk = TimeSpan.FromHours(Math.Max(_settings.ChunkHours, tier.Period.TotalHours));
        for (var from = day; from < day.AddDays(1); from += chunk)
        {
            await _db.ExecAsync(RollupSql.Rollup(source.Table, target.Table, columns, tier.Period, from, from + chunk), token);
        }

        // The drop check counts these rows, so they must be applied before it can run.
        await WaitForWalAsync(target.Table, token);
        _logger.Information("History retention: rolled {Source} {Day:yyyy-MM-dd} into {Target}", source.Table, day, target.Table);
    }

    /// <summary>
    /// Drops the days of level <paramref name="index"/> that are past its retention, but only days
    /// whose sample count is matched exactly by the tiers that replace it: every tier for a raw day
    /// (all of them are computed from it), the next tier for a tier's day. A raw day that does not
    /// match (rows that landed after it was rolled up) is recomputed in every tier and left for a
    /// later cycle; a tier's day that does not match is kept, since its raw rows are gone.
    /// </summary>
    private async Task DropExpiredAsync(List<Level> levels, int index, DateTime now, CancellationToken token)
    {
        var level = levels[index];
        if (level.RetentionDays == 0) return;
        var replacements = level.IsRaw ? levels.Skip(1).ToList() : new List<Level> { levels[index + 1] };
        var replacedUntil = DateTime.MaxValue;
        foreach (var replacement in replacements)
        {
            if (!_doneUntil.TryGetValue(replacement.Table, out var done)) return;
            if (done < replacedUntil) replacedUntil = done;
        }

        var cutoff = FloorDay(now).AddDays(-level.RetentionDays);
        var wouldDrop = new List<string>();
        foreach (var row in await _db.ExecAsync(RollupSql.Partitions(level.Table), token))
        {
            var name = row[0]?.ToString() ?? string.Empty;
            if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start))
            {
                continue; // a split or non-day partition: never dropped by name
            }

            var end = start.AddDays(1);
            if (end > cutoff || end > replacedUntil) continue;

            var have = await ScalarLongAsync(RollupSql.SampleCount(level.Table, level.IsRaw, start, end), token);
            var mismatch = false;
            foreach (var replacement in replacements)
            {
                var rolled = await ScalarLongAsync(RollupSql.SampleCount(replacement.Table, false, start, end), token);
                if (rolled == have) continue;
                mismatch = true;
                _logger.Warning(
                    "History retention: {Table} {Day} has {Have} samples but {Replacement} accounts for {Rolled}; not dropping it",
                    level.Table, name, have, replacement.Table, rolled);
            }

            if (mismatch)
            {
                if (level.IsRaw)
                {
                    foreach (var replacement in replacements) await RollupDayAsync(level, replacement, start, token);
                }

                continue;
            }

            if (!_settings.DropEnabled)
            {
                wouldDrop.Add(name);
                continue;
            }

            await _db.ExecAsync(RollupSql.DropPartition(level.Table, name), token);
            _logger.Information("History retention: dropped {Table} {Day} ({Samples} samples, verified in {Replacements})",
                level.Table, name, have, string.Join(",", replacements.Select(r => r.Table)));
        }

        if (wouldDrop.Count > 0)
        {
            _logger.Information(
                "History retention (dry-run): would drop {Count} verified partitions of {Table}, {First} to {Last}",
                wouldDrop.Count, level.Table, wouldDrop[0], wouldDrop[^1]);
        }
    }

    private async Task EnsureRollupTableAsync(Level level, HistoryColumns rawColumns, CancellationToken token)
    {
        await _db.ExecAsync(RollupSql.CreateRollupTable(level.Table, rawColumns, level.Tier!), token);
        var existing = await ReadColumnsAsync(level.Table, token);
        foreach (var column in rawColumns.Values.Except(existing.Values))
        {
            await _db.ExecAsync(RollupSql.AddColumn(level.Table, column), token);
            _logger.Information("History retention: added column {Column} to {Table}", column, level.Table);
        }

        var extraKeys = rawColumns.Keys.Except(existing.Keys).ToList();
        if (extraKeys.Count > 0)
        {
            _logger.Warning("History retention: {Table} does not group by the newer key columns {Keys}; they are averaged across", level.Table, string.Join(",", extraKeys));
        }
    }

    private async Task WaitForWalAsync(string table, CancellationToken token)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var rows = await _db.ExecAsync(RollupSql.WalStatus(table), token);
            if (rows.Count == 0) return; // not a WAL table
            var row = rows[0];
            if (row[0]?.Value<bool>() == true)
            {
                throw new QuestDbSqlException($"{table} is suspended; its WAL is not being applied");
            }

            if (row[1]!.Value<long>() >= row[2]!.Value<long>()) return;
            if (waited.Elapsed > WalApplyTimeout)
            {
                throw new TimeoutException($"{table} did not apply its WAL within {WalApplyTimeout}");
            }

            await _delay(TimeSpan.FromSeconds(1), token);
        }
    }

    private async Task LoadStateAsync(CancellationToken token)
    {
        if (_stateLoaded) return;
        await _db.ExecAsync(RollupSql.CreateStateTable(StateTable), token);
        foreach (var row in await _db.ExecAsync(RollupSql.ReadState(StateTable), token))
        {
            var target = row[0]?.ToString();
            var doneUntil = ParseTimestamp(row[1]);
            if (target != null && doneUntil != null) _doneUntil[target] = doneUntil.Value;
        }

        _stateLoaded = true;
    }

    private async Task SaveStateAsync(string target, DateTime doneUntil, CancellationToken token)
    {
        _doneUntil[target] = doneUntil;
        await _db.ExecAsync(RollupSql.WriteState(StateTable, target, doneUntil, _utcNow()), token);
    }

    private async Task<bool> TableExistsAsync(string table, CancellationToken token) =>
        await ScalarLongAsync(RollupSql.TableExists(table), token) > 0;

    private async Task<HistoryColumns> ReadColumnsAsync(string table, CancellationToken token)
    {
        var rows = await _db.ExecAsync(RollupSql.TableColumns(table), token);
        return HistoryColumns.FromTableColumns(rows.Select(r => (r[0]!.ToString(), r[1]!.ToString())));
    }

    private async Task<DateTime?> MinTimestampAsync(string table, CancellationToken token)
    {
        var rows = await _db.ExecAsync(RollupSql.MinTimestamp(table), token);
        return rows.Count == 0 ? null : ParseTimestamp(rows[0][0]);
    }

    private async Task<long> ScalarLongAsync(string sql, CancellationToken token)
    {
        var rows = await _db.ExecAsync(sql, token);
        var cell = rows.Count == 0 ? null : rows[0][0];
        return cell == null || cell.Type == JTokenType.Null ? 0 : cell.Value<long>();
    }

    internal static DateTime? ParseTimestamp(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null) return null;
        if (token.Type == JTokenType.Date) return token.Value<DateTime>().ToUniversalTime();
        return DateTime.Parse(token.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    }

    internal static DateTime FloorDay(DateTime utc) => new(utc.Year, utc.Month, utc.Day, 0, 0, 0, DateTimeKind.Utc);
}
