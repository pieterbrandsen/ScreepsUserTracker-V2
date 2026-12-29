using System.Collections.Specialized;
using UserTrackerShared.Helpers;
using Xunit;

namespace UserTracker.Tests.Helpers;

public class AppSettingsReaderTests
{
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
