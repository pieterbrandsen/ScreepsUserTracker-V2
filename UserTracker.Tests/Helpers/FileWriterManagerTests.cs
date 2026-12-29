using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UserTrackerShared.Helpers;
using UserTrackerShared.States;
using Xunit;

namespace UserTracker.Tests.Helpers;

public class FileWriterManagerTests
{
    [Fact]
    public void GenerateHistoryFile_AddsEntryToCacheOnlyOnce()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "UserTrackerTests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempRoot);
        ConfigSettingsState.ObjectsFolder = tempRoot;

        var historyCache = (ConcurrentDictionary<string, JObject>)typeof(FileWriterManager)
            .GetField("HistoryCache", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        historyCache.Clear();

        var roomData = new JObject
        {
            ["room"] = "E1S1",
            ["base"] = 123
        };

        FileWriterManager.GenerateHistoryFile(roomData);
        Assert.Single(historyCache);
        var key = historyCache.Keys.Single();
        Assert.Equal(Path.Combine("History", "123", "E1S1"), key);

        FileWriterManager.GenerateHistoryFile(roomData);
        Assert.Single(historyCache);

        try
        {
            Directory.Delete(tempRoot, true);
        }
        catch
        {
        }
        historyCache.Clear();
        ConfigSettingsState.ObjectsFolder = string.Empty;
    }

    [Fact]
    public void GenerateHistoryFile_UsesRunScopedPathWhenRunHistoryIsEnabled()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "UserTrackerTests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempRoot);
        var previousRoot = ConfigSettingsState.ObjectsFolder;
        var previousRunHistory = ConfigSettingsState.RunHistoryEnabled;
        ConfigSettingsState.ObjectsFolder = tempRoot;
        ConfigSettingsState.RunHistoryEnabled = true;

        var historyCache = (ConcurrentDictionary<string, JObject>)typeof(FileWriterManager)
            .GetField("HistoryCache", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        historyCache.Clear();

        FileWriterManager.GenerateHistoryFile(new JObject
        {
            ["room"] = "E1S1",
            ["base"] = 123
        }, "run-test");

        Assert.Equal(Path.Combine("Runs", "run-test", "History", "123", "E1S1"), historyCache.Keys.Single());

        historyCache.Clear();
        ConfigSettingsState.ObjectsFolder = previousRoot;
        ConfigSettingsState.RunHistoryEnabled = previousRunHistory;
        Directory.Delete(tempRoot, true);
    }
}
