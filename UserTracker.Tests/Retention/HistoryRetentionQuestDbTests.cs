using UserTrackerShared.Retention;
using Xunit;
using Xunit.Abstractions;

namespace UserTracker.Tests.Retention;

/// <summary>
/// End to end against a real QuestDB, on scratch tables named zzretit*_ that are dropped
/// afterwards. Opt-in: set RETENTION_IT_QUESTDB_HOST (and _PORT, _USER, _PASSWORD) to run it;
/// without them the test passes without doing anything.
///
/// It proves the invariants the job exists for: rollups account for every raw row and reproduce
/// the raw averages, dry-run never drops, a day is dropped only after the next tier verifies it,
/// a row that lands after its day was rolled up stops the drop until the day is recomputed, and a
/// column added to the raw table reaches the rollups.
/// </summary>
public class HistoryRetentionQuestDbTests
{
    private readonly ITestOutputHelper _output;

    public HistoryRetentionQuestDbTests(ITestOutputHelper output) => _output = output;

    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const int Days = 24;
    private const int Rooms = 4;
    private const int RowsPerRoomPerDay = 144; // one per 10 minutes

    [Fact]
    public async Task RollsUpVerifiesAndDropsOnARealQuestDb()
    {
        var host = Environment.GetEnvironmentVariable("RETENTION_IT_QUESTDB_HOST");
        if (string.IsNullOrEmpty(host))
        {
            _output.WriteLine("RETENTION_IT_QUESTDB_HOST not set; skipped.");
            return;
        }

        var db = new QuestDbHttpSql(
            host,
            int.Parse(Environment.GetEnvironmentVariable("RETENTION_IT_QUESTDB_PORT") ?? "9000"),
            Environment.GetEnvironmentVariable("RETENTION_IT_QUESTDB_USER") ?? string.Empty,
            Environment.GetEnvironmentVariable("RETENTION_IT_QUESTDB_PASSWORD") ?? string.Empty,
            TimeSpan.FromMinutes(5));
        var server = "zzretit" + Guid.NewGuid().ToString("N")[..8];
        var raw = $"{server}_room_history";
        var tiers = new[] { "1h", "6h", "1d" };
        var token = CancellationToken.None;

        try
        {
            await db.ExecAsync(
                $"CREATE TABLE {raw} (shard SYMBOL, room SYMBOL, \"user\" SYMBOL, tick LONG, a DOUBLE, b DOUBLE, timestamp TIMESTAMP) " +
                "TIMESTAMP(timestamp) PARTITION BY DAY WAL DEDUP UPSERT KEYS(timestamp, shard, room, \"user\", tick)", token);
            // b is null on some rows and unevenly so: most of each day's first four hours, and
            // never after. Nulls are per column in the real tables (a window can lack creeps but
            // still have a controller), so an average must ignore them per column, and a tier
            // that weighted another tier's averages by row count would get these days wrong.
            await db.ExecAsync(
                $"INSERT INTO {raw} SELECT 'shard0', 'W' || (x % {Rooms}) || 'N1', 'u' || (x % {Rooms}), x * 100, (x * 7) % 17, " +
                $"CASE WHEN ((x - 1) / {Rooms}) % {RowsPerRoomPerDay} < 24 AND x % 5 != 0 THEN CAST(NULL AS DOUBLE) ELSE ((x * 11) % 13)::double END, " +
                $"dateadd('m', ((x - 1) / {Rooms} * 10)::int, {RollupSql.Literal(Start)}) " +
                $"FROM long_sequence({Days * Rooms * RowsPerRoomPerDay})", token);
            await WaitApplied(db, raw);
            const long total = Days * Rooms * RowsPerRoomPerDay;
            Assert.True(await Long(db, $"SELECT count() - count(b) FROM {raw}") > 0, "the test data must contain null b values");
            Assert.Equal(total, await Long(db, $"SELECT count() FROM {raw}"));

            var now = new DateTime(2026, 1, 25, 12, 0, 0, DateTimeKind.Utc);
            HistoryRetentionManager Manager(bool drop) => new(db, new HistoryRetentionSettings
            {
                Enabled = true,
                DropEnabled = drop,
                Tables = new[] { "room_history" },
                RawRetentionDays = 14,
                Tiers = HistoryRetentionSettings.ParseTiers("1h:16,6h:18,1d:0"),
                DaysPerCycle = 100,
            }, server, () => now);

            // Dry run: everything rolled up, nothing dropped.
            Assert.False(await Manager(drop: false).RunCycleAsync(token));
            Assert.Equal(Days, await Long(db, $"SELECT count() FROM table_partitions('{raw}')"));
            foreach (var tier in tiers)
            {
                Assert.Equal(total, await Long(db, $"SELECT sum(samples) FROM {raw}_{tier}"));
            }

            // Every tier reproduces the raw averages over its period exactly, nulls included.
            foreach (var tier in tiers)
            {
                foreach (var column in new[] { "a", "b" })
                {
                    var compared = $"FROM (SELECT timestamp, room, avg({column}) v, count() n FROM {raw} SAMPLE BY {tier} ALIGN TO CALENDAR) r " +
                                   $"JOIN {raw}_{tier} t ON r.timestamp = t.timestamp AND r.room = t.room";
                    var worst = await Double(db, $"SELECT max(abs(r.v - t.{column})) {compared}");
                    Assert.True(worst < 1e-9, $"{tier} {column} differs from raw by {worst}");
                    Assert.Equal(0, await Long(db, $"SELECT count() {compared} WHERE r.n != t.samples"));
                }
            }

            Assert.Equal(Days * Rooms, await Long(db, $"SELECT count() FROM {raw}_1d"));

            // A column the tracker starts writing later reaches every tier.
            await db.ExecAsync($"ALTER TABLE {raw} ADD COLUMN c DOUBLE", token);

            // Drops on, with fresh state read back from the database: raw keeps 14 days before
            // 2026-01-25 (Jan 11 on), 1h keeps 16 (Jan 9 on), 6h keeps 18 (Jan 7 on), 1d all.
            Assert.False(await Manager(drop: true).RunCycleAsync(token));
            Assert.Equal(new DateTime(2026, 1, 11, 0, 0, 0, DateTimeKind.Utc), await Min(db, raw));
            Assert.Equal(new DateTime(2026, 1, 9, 0, 0, 0, DateTimeKind.Utc), await Min(db, $"{raw}_1h"));
            Assert.Equal(new DateTime(2026, 1, 7, 0, 0, 0, DateTimeKind.Utc), await Min(db, $"{raw}_6h"));
            Assert.Equal(Start, await Min(db, $"{raw}_1d"));
            Assert.Equal(total, await Long(db, $"SELECT sum(samples) FROM {raw}_1d"));
            foreach (var tier in tiers)
            {
                Assert.Equal(1, await Long(db, $"SELECT count() FROM table_columns('{raw}_{tier}') WHERE \"column\" = 'c'"));
            }

            // A row lands for Jan 20 after Jan 20 was rolled up. Ten days later Jan 20 is past raw
            // retention, but its 1h rollup is one sample short: it must be recomputed, not dropped.
            await db.ExecAsync(
                $"INSERT INTO {raw} (shard, room, \"user\", tick, a, b, c, timestamp) " +
                $"VALUES ('shard0', 'W9N1', 'u9', 1, 5, 5, 5, '2026-01-20T12:00:00.000000Z')", token);
            await WaitApplied(db, raw);
            now = new DateTime(2026, 2, 4, 12, 0, 0, DateTimeKind.Utc);
            var manager = Manager(drop: true);
            await manager.RunCycleAsync(token);
            Assert.True(await Long(db, $"SELECT count() FROM {raw} WHERE timestamp IN '2026-01-20'") > 0);
            Assert.Equal(0, await Long(db, $"SELECT count() FROM {raw} WHERE timestamp IN '2026-01-19'"));

            // Recomputed in every tier, so the next cycle verifies and drops it.
            await manager.RunCycleAsync(token);
            Assert.Equal(0, await Long(db, $"SELECT count() FROM {raw} WHERE timestamp IN '2026-01-20'"));
            Assert.Equal(total + 1, await Long(db, $"SELECT sum(samples) FROM {raw}_1d"));
            Assert.Equal(5.0, await Double(db, $"SELECT c FROM {raw}_1d WHERE room = 'W9N1'"));
        }
        finally
        {
            // RETENTION_IT_KEEP=1 leaves the tables in place to inspect a failure.
            _output.WriteLine($"scratch tables: {server}_*");
            var keep = Environment.GetEnvironmentVariable("RETENTION_IT_KEEP") == "1";
            foreach (var table in new[] { raw }.Concat(tiers.Select(t => $"{raw}_{t}")).Append($"{server}_rollup_state"))
            {
                if (keep) break;
                try { await db.ExecAsync($"DROP TABLE IF EXISTS {table}", token); }
                catch (Exception ex) { _output.WriteLine($"cleanup of {table} failed: {ex.Message}"); }
            }
        }
    }

    private static async Task<long> Long(IQuestDbSql db, string sql)
    {
        var rows = await db.ExecAsync(sql, CancellationToken.None);
        return rows.Count == 0 || rows[0][0]!.Type == Newtonsoft.Json.Linq.JTokenType.Null ? 0 : rows[0][0]!.ToObject<long>();
    }

    private static async Task<double> Double(IQuestDbSql db, string sql)
    {
        var rows = await db.ExecAsync(sql, CancellationToken.None);
        return rows[0][0]!.ToObject<double>();
    }

    private static async Task<DateTime?> Min(IQuestDbSql db, string table)
    {
        var rows = await db.ExecAsync($"SELECT min(timestamp) FROM {table}", CancellationToken.None);
        return HistoryRetentionManager.ParseTimestamp(rows[0][0]);
    }

    private static async Task WaitApplied(IQuestDbSql db, string table)
    {
        for (var i = 0; i < 120; i++)
        {
            var rows = await db.ExecAsync(RollupSql.WalStatus(table), CancellationToken.None);
            if (rows.Count > 0 && rows[0][1]!.ToObject<long>() >= rows[0][2]!.ToObject<long>()) return;
            await Task.Delay(500);
        }

        throw new TimeoutException($"{table} WAL not applied");
    }
}
