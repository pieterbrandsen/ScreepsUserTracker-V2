using System;
using System.Collections.Specialized;
using UserTrackerShared.Helpers;
using Xunit;

namespace UserTracker.Tests.Helpers;

public class AppSettingsReaderTests
{
    [Fact]
    public void A_setting_in_the_environment_goes_before_the_file()
    {
        Environment.SetEnvironmentVariable("TRACKER_only_this_test", "outside");
        try
        {
            var reader = new AppSettingsReader(new NameValueCollection { ["only_this_test"] = "file", ["another"] = "file" });
            Assert.Equal("outside", reader.GetRequiredString("only_this_test"));
            Assert.Equal("file", reader.GetString("another"));
        }
        finally { Environment.SetEnvironmentVariable("TRACKER_only_this_test", null); }
    }

    [Fact]
    public void Admin_utils_answers_with_parts_of_a_millisecond_are_read_and_nameless_accounts_left_out()
    {
        var stats = Newtonsoft.Json.JsonConvert.DeserializeObject<UserTrackerShared.Models.ScreepsAPI.AdminUtilsResponse>(
            """{"objects":{"all":1,"creeps":1},"ticks":{"avg":50.05,"min":49.5,"max":55.1,"maxDeviation":5.4},"users":[{"id":"1","username":"Marvin","rcl":{},"cpu":30,"lastUsedCpu":16.25},{"id":"2","username":"","rcl":{}}]}""")!;
        var dto = new UserTrackerShared.Models.ScreepsAPI.AdminUtilsDto(stats);
        Assert.Equal(16.25, Assert.Single(dto.Users).Value.LastUsedCpu);
        Assert.Equal(49.5, dto.Ticks.Minimum);
    }

    [Fact]
    public void Constructor_ThrowsForNullSettings()
    {
        Assert.Throws<System.ArgumentNullException>(() => new AppSettingsReader(null!));
    }

    [Fact]
    public void GetString_UsesDefaultWhenMissing()
    {
        var reader = new AppSettingsReader(new NameValueCollection());
        Assert.Equal("fallback", reader.GetString("missing", "fallback"));
    }

    [Fact]
    public void GetString_ReturnsValue()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["key"] = "value" });
        Assert.Equal("value", reader.GetString("key"));
    }

    [Fact]
    public void GetRequiredString_ReturnsValue_WhenPresent()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["required"] = "value" });
        Assert.Equal("value", reader.GetRequiredString("required"));
    }

    [Fact]
    public void GetRequiredString_Throws_WhenMissing()
    {
        var reader = new AppSettingsReader(new NameValueCollection());
        Assert.Throws<System.ArgumentException>(() => reader.GetRequiredString("key"));
    }

    [Fact]
    public void GetRequiredInt_ReturnsValue_WhenValid()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["number"] = "42" });
        Assert.Equal(42, reader.GetRequiredInt("number"));
    }

    [Fact]
    public void GetRequiredInt_Throws_WhenInvalid()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["number"] = "notanint" });
        Assert.Throws<System.ArgumentException>(() => reader.GetRequiredInt("number"));
    }

    [Fact]
    public void GetBool_DefaultsOnlyWhenAbsent_AndRejectsInvalidValues()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["on"] = "true", ["off"] = "0", ["invalid"] = "maybe" });
        Assert.False(reader.GetBool("missing"));
        Assert.True(reader.GetBool("missing", true));
        Assert.True(reader.GetBool("on"));
        Assert.False(reader.GetBool("off", true));
        Assert.Throws<ArgumentException>(() => reader.GetBool("invalid"));
    }

    [Fact]
    public void GetRequiredBool_ReturnsTrue_WhenOne()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["flag"] = "1" });
        Assert.True(reader.GetRequiredBool("flag"));
    }

    [Fact]
    public void GetRequiredBool_ReturnsFalse_WhenZero()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["flag"] = "0" });
        Assert.False(reader.GetRequiredBool("flag"));
    }

    [Fact]
    public void GetRequiredBool_ReturnsBool_WhenText()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["flag"] = "true" });
        Assert.True(reader.GetRequiredBool("flag"));
    }

    [Fact]
    public void GetRequiredBool_Throws_WhenInvalid()
    {
        var reader = new AppSettingsReader(new NameValueCollection { ["flag"] = "maybe" });
        Assert.Throws<System.ArgumentException>(() => reader.GetRequiredBool("flag"));
    }

    [Fact]
    public void GetInt_UsesTheConfiguredValueWhenItIsThere()
    {
        var reader = new AppSettingsReader(new NameValueCollection { { "HISTORY_REQUEST_CONCURRENCY", "300" } });

        Assert.Equal(300, reader.GetInt("HISTORY_REQUEST_CONCURRENCY", 100));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("many")]
    [InlineData("0")]
    [InlineData("-5")]
    public void GetInt_FallsBackRatherThanThrowing(string? value)
    {
        // Every existing config predates this key, and a tuning knob with a typo in it should not
        // stop a tracker from starting. Zero and negative fall back too: a semaphore built from
        // either would deadlock or throw at the first request.
        var settings = new NameValueCollection();
        if (value != null) settings.Add("HISTORY_REQUEST_CONCURRENCY", value);
        var reader = new AppSettingsReader(settings);

        Assert.Equal(100, reader.GetInt("HISTORY_REQUEST_CONCURRENCY", 100));
    }
}
