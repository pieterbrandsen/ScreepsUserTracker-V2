using System.Collections.Specialized;
using UserTrackerShared.Retention;
using Xunit;

namespace UserTracker.Tests.Retention;

public class HistoryRetentionSettingsTests
{
    [Fact]
    public void Defaults_AreOffAndDryRun()
    {
        var settings = HistoryRetentionSettings.FromAppSettings(new NameValueCollection());

        Assert.False(settings.Enabled);
        Assert.False(settings.DropEnabled);
        Assert.Equal(new[] { "room_history", "user_history" }, settings.Tables);
        Assert.Equal(14, settings.RawRetentionDays);
        Assert.Equal(
            new[] { ("1h", 1.0, 180), ("6h", 6.0, 365), ("1d", 24.0, 0) },
            settings.Tiers.Select(t => (t.Name, t.Period.TotalHours, t.RetentionDays)));
    }

    [Fact]
    public void FromAppSettings_ReadsEveryKey()
    {
        var settings = HistoryRetentionSettings.FromAppSettings(new NameValueCollection
        {
            ["HISTORY_RETENTION_ENABLED"] = "true",
            ["HISTORY_RETENTION_DROP_ENABLED"] = "1",
            ["HISTORY_RETENTION_TABLES"] = " room_history , global_history ",
            ["HISTORY_RETENTION_RAW_DAYS"] = "7",
            ["HISTORY_RETENTION_TIERS"] = "2h:30,1d:0",
            ["HISTORY_RETENTION_SETTLE_HOURS"] = "3",
            ["HISTORY_RETENTION_INTERVAL_MINUTES"] = "15",
            ["HISTORY_RETENTION_CHUNK_HOURS"] = "12",
            ["HISTORY_RETENTION_DAYS_PER_CYCLE"] = "4",
        });

        Assert.True(settings.Enabled);
        Assert.True(settings.DropEnabled);
        Assert.Equal(new[] { "room_history", "global_history" }, settings.Tables);
        Assert.Equal(7, settings.RawRetentionDays);
        Assert.Equal(2, settings.Tiers.Count);
        Assert.Equal(TimeSpan.FromHours(3), settings.Settle);
        Assert.Equal(TimeSpan.FromMinutes(15), settings.Interval);
        Assert.Equal(12, settings.ChunkHours);
        Assert.Equal(4, settings.DaysPerCycle);
    }

    [Theory]
    [InlineData("1h:180,6h:365,1d:30", "kept forever")]      // the last tier would delete data outright
    [InlineData("1h:180,6h:100,1d:0", "kept longer")]        // 6h would be dropped before the 1h days it is built from
    [InlineData("1h:10,1d:0", "kept longer")]                // shorter than the raw days it is built from
    [InlineData("6h:180,1h:365,1d:0", "coarser")]
    [InlineData("5h:180,1d:0", "divide one day")]
    [InlineData("2d:0", "divide one day")]
    [InlineData("1h", "Invalid rollup tier")]
    [InlineData("1w:0", "Invalid rollup period")]
    public void InvalidTiers_AreRejectedAtStartup(string tiers, string message)
    {
        var ex = Assert.Throws<ArgumentException>(() => HistoryRetentionSettings.FromAppSettings(new NameValueCollection
        {
            ["HISTORY_RETENTION_TIERS"] = tiers,
        }));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void ChunkHoursThatDoNotDivideADay_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => HistoryRetentionSettings.FromAppSettings(new NameValueCollection
        {
            ["HISTORY_RETENTION_CHUNK_HOURS"] = "5",
        }));
    }
}
