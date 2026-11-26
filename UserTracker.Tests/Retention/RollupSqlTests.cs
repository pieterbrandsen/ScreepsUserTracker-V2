using UserTrackerShared.Retention;
using Xunit;

namespace UserTracker.Tests.Retention;

public class RollupSqlTests
{
    private static readonly HistoryColumns Columns = HistoryColumns.FromTableColumns(new[]
    {
        ("shard", "SYMBOL"), ("room", "SYMBOL"), ("user", "SYMBOL"),
        ("tick", "LONG"), ("creepcount", "DOUBLE"), ("ownedroomcount", "LONG"),
        ("note", "VARCHAR"), ("timestamp", "TIMESTAMP"),
    });

    private static readonly DateTime From = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Columns_AreSplitIntoKeysTickAndNumericValues()
    {
        Assert.Equal(new[] { "shard", "room", "user" }, Columns.Keys);
        Assert.Equal("tick", Columns.TickColumn);
        Assert.Equal(new[] { "creepcount", "ownedroomcount" }, Columns.Values); // VARCHAR cannot be averaged
    }

    [Fact]
    public void RollupTable_DedupsOnTimestampAndKeys_AndIsPartitionedForItsDrops()
    {
        var hourly = RollupSql.CreateRollupTable("mmo_room_history_1h", Columns, new RollupTier("1h", TimeSpan.FromHours(1), 180));
        var daily = RollupSql.CreateRollupTable("mmo_room_history_1d", Columns, new RollupTier("1d", TimeSpan.FromDays(1), 0));

        Assert.Contains("DEDUP UPSERT KEYS(\"timestamp\", \"shard\", \"room\", \"user\")", hourly);
        Assert.Contains("\"samples\" LONG", hourly);
        Assert.Contains("\"ownedroomcount\" DOUBLE", hourly);
        Assert.Contains("PARTITION BY DAY", hourly);
        Assert.Contains("PARTITION BY MONTH", daily);
    }

    [Fact]
    public void RawRollup_AveragesAndCountsRows()
    {
        var sql = RollupSql.Rollup("mmo_room_history", true, "mmo_room_history_1h", Columns, TimeSpan.FromHours(1), From, From.AddHours(6));

        Assert.StartsWith("INSERT INTO mmo_room_history_1h (\"timestamp\", \"shard\", \"room\", \"user\", \"tick\", \"samples\", \"creepcount\", \"ownedroomcount\") SELECT", sql);
        Assert.Contains("min(\"tick\"), count(), avg(\"creepcount\"), avg(\"ownedroomcount\")", sql);
        Assert.Contains("\"timestamp\" >= '2026-11-20T00:00:00.000000Z' AND \"timestamp\" < '2026-11-20T06:00:00.000000Z'", sql);
        Assert.EndsWith("SAMPLE BY 1h ALIGN TO CALENDAR", sql);
    }

    [Fact]
    public void TierRollup_WeightsBySamplesPresentPerColumn()
    {
        var sql = RollupSql.Rollup("mmo_room_history_1h", false, "mmo_room_history_6h", Columns, TimeSpan.FromHours(6), From, From.AddDays(1));

        Assert.Contains("sum(\"samples\")", sql);
        Assert.Contains("sum(\"creepcount\" * \"samples\") / nullif(sum(CASE WHEN \"creepcount\" IS NULL THEN 0 ELSE \"samples\" END), 0)", sql);
        Assert.EndsWith("SAMPLE BY 6h ALIGN TO CALENDAR", sql);
    }

    [Fact]
    public void DailyInterval_IsWrittenInDays()
    {
        Assert.Equal("1d", RollupSql.Interval(TimeSpan.FromDays(1)));
        Assert.Equal("6h", RollupSql.Interval(TimeSpan.FromHours(6)));
    }

    [Fact]
    public void SampleCount_CountsRowsForRawAndSumsSamplesForTiers()
    {
        Assert.StartsWith("SELECT count() FROM mmo_room_history WHERE", RollupSql.SampleCount("mmo_room_history", true, From, From.AddDays(1)));
        Assert.StartsWith("SELECT sum(\"samples\") FROM mmo_room_history_1h WHERE", RollupSql.SampleCount("mmo_room_history_1h", false, From, From.AddDays(1)));
    }

    [Fact]
    public void Quote_EscapesEmbeddedQuotes()
    {
        Assert.Equal("\"a\"\"b\"", RollupSql.Quote("a\"b"));
    }
}
