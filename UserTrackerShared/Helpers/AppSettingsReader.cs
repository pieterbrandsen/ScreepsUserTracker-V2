using System.Collections.Specialized;

namespace UserTrackerShared.Helpers;

internal sealed class AppSettingsReader
{
    private readonly NameValueCollection _settings;

    public AppSettingsReader(NameValueCollection settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>
    /// TRACKER_&lt;key&gt; in the environment goes before the config file, so one image can follow any server
    /// (the server creator starts one tracker for each server it makes).
    /// </summary>
    private string? Read(string key) => Environment.GetEnvironmentVariable("TRACKER_" + key) ?? _settings[key];

    public string GetString(string key, string defaultValue = "")
    {
        return Read(key) ?? defaultValue;
    }

    public string GetRequiredString(string key)
    {
        var value = Read(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Missing appSetting '{key}'.");
        }

        return value;
    }

    /// <summary>
    /// An optional int, so a setting can be added without every existing config file having to
    /// carry it. Falls back on missing *and* unparseable rather than throwing: this is tuning,
    /// and a typo in it should not stop a tracker from starting.
    /// </summary>
    public int GetInt(string key, int defaultValue)
    {
        var value = Read(key);
        return int.TryParse(value, out var result) && result > 0 ? result : defaultValue;
    }

    public int GetRequiredInt(string key)
    {
        var value = Read(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Missing appSetting '{key}'.");
        }

        if (int.TryParse(value, out var result))
        {
            return result;
        }

        throw new ArgumentException($"Invalid appSetting '{key}' (expected int).");
    }

    public bool GetBool(string key, bool defaultValue = false)
    {
        return Read(key) == null ? defaultValue : GetRequiredBool(key);
    }

    public bool GetRequiredBool(string key)
    {
        var value = Read(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Missing appSetting '{key}'.");
        }

        if (bool.TryParse(value, out var result))
        {
            return result;
        }

        if (int.TryParse(value, out var intValue) && (intValue == 0 || intValue == 1))
        {
            return intValue == 1;
        }

        throw new ArgumentException($"Invalid appSetting '{key}' (expected bool).");
    }
}
