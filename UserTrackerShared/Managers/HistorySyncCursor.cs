using System.Globalization;
using UserTrackerShared.Helpers;
using UserTrackerShared.States;

namespace UserTrackerShared.Managers;

/// <summary>
/// Durable, constant-time synchronization cursors. Each shard has its own file so concurrently
/// syncing shards never contend over or overwrite a shared state document.
/// </summary>
internal static class HistorySyncCursor
{
    private static string PathFor(string shard)
    {
        var server = SafeName(ConfigSettingsState.ServerName);
        var safeShard = SafeName(shard);
        return Path.Combine(ConfigSettingsState.LogsFolder, "sync-cursors", $"{server}-{safeShard}.tick");
    }

    private static string SafeName(string value)
    {
        var chars = value.Select(character => char.IsLetterOrDigit(character) || character is '-' or '_'
            ? character
            : '_').ToArray();
        return new string(chars);
    }

    public static long? Read(string shard)
    {
        try
        {
            var path = PathFor(shard);
            if (!File.Exists(path)) return null;
            return long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var tick) && tick >= 0
                ? tick
                : null;
        }
        catch
        {
            // A missing or damaged cursor only causes the one-time database migration path.
            return null;
        }
    }

    public static void Write(string shard, long tick)
    {
        try
        {
            var path = PathFor(shard);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporaryPath, tick.ToString(CultureInfo.InvariantCulture));
            File.Move(temporaryPath, path, true);
        }
        catch (Exception ex)
        {
            Logger.GetLogger(LogCategory.Shard).Warning(
                ex, "Could not persist history synchronization cursor for shard {Shard} at tick {Tick}",
                shard, tick);
        }
    }
}
