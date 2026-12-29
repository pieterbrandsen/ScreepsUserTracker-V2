using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Timers;
using UserTrackerShared.Managers;
using UserTrackerShared.States;
using UserTrackerShared.Utilities;
using Timer = System.Timers.Timer;

namespace UserTrackerShared.Helpers
{
    public static class FileWriterManager
    {
        private static string HistoryDirectoryPath => Path.Combine(ConfigSettingsState.ObjectsFolder, "History");
        private static string KeysDirectoryPath => Path.Combine(ConfigSettingsState.ObjectsFolder, "Keys");

        private static readonly ConcurrentDictionary<string, JObject> HistoryCache = new();

        private static bool _isFlushing;
        private static bool _isInitialized;
        public static void EnsureInitialized()
        {
            if (_isInitialized) return;
            _isInitialized = true;
            Init();
        }

        static void Init()
        {
            Directory.CreateDirectory(HistoryDirectoryPath);
            Directory.CreateDirectory(KeysDirectoryPath);

            var backgroundFlushTimer = new Timer(10 * 1000);
            backgroundFlushTimer.Elapsed += OnBackgroundFlushTimer;
            backgroundFlushTimer.AutoReset = true;
            backgroundFlushTimer.Enabled = true;
        }

        public static void GenerateHistoryFile(JObject roomData, string runId = "")
        {
            EnsureInitialized();

            var room = "";
            roomData.TryGetValue("room", out JToken? jTokenRoom);
            if (jTokenRoom != null) room = jTokenRoom.Value<string>() ?? string.Empty;

            long baseTick = 0;
            roomData.TryGetValue("base", out JToken? jTokenBase);
            if (jTokenBase != null) baseTick = jTokenBase.Value<long>();

            var key = GetHistoryKey(baseTick, room, runId);
            string filePath = Path.Combine(ConfigSettingsState.ObjectsFolder, $"{key}.json");
            if (File.Exists(filePath)) return;
            HistoryCache.AddOrUpdate(key, _ => roomData, (_, existing) =>
            {
                return existing;
            });
        }

        private static string GetHistoryKey(long baseTick, string room, string runId)
        {
            var safeRoom = RunHistoryManager.Sanitize(room);
            if (ConfigSettingsState.RunHistoryEnabled && !string.IsNullOrWhiteSpace(runId))
            {
                return Path.Combine("Runs", RunHistoryManager.Sanitize(runId), "History", baseTick.ToString(), safeRoom);
            }

            return Path.Combine("History", baseTick.ToString(), safeRoom);
        }

        private static async Task WriteHistoryFile(string key, SemaphoreSlim semaphore)
        {
            try
            {
                if (HistoryCache.TryRemove(key, out JObject? obj))
                {
                    if (obj == null) return;
                    string filePath = Path.Combine(ConfigSettingsState.ObjectsFolder, $"{key}.json");
                    string tickDir = Path.GetDirectoryName(filePath)!;
                    if (!Directory.Exists(tickDir))
                    {
                        Directory.CreateDirectory(tickDir);
                    }

                    var json = JsonConvert.SerializeObject(obj, Formatting.Indented);

                    try
                    {
                        await File.WriteAllTextAsync(filePath, json);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }
            }
            catch (Exception ex)
            {
                Screen.AddLog($"Error writing file for key {key}: {ex.Message}");
            }
        }

        private static async void OnBackgroundFlushTimer(Object? source, ElapsedEventArgs? e)
        {
            if (_isFlushing) return;
            _isFlushing = true;
            try
            {
                SemaphoreSlim semaphore = new SemaphoreSlim(10000); // Limit concurrent writes to avoid overloading the disk

                IEnumerable<string> historyKeys;
                lock (HistoryCache)
                {
                    // Extract keys upfront to minimize lock time
                    historyKeys = HistoryCache.Keys.ToArray();
                }

                var historyTasks = new List<Task>();
                foreach (var key in historyKeys)
                {
                    await semaphore.WaitAsync(); // Throttle writes
                    historyTasks.Add(WriteHistoryFile(key, semaphore));
                }
                await Task.WhenAll(historyTasks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Unexpected error in BackgroundFlush: {ex.Message}");
            }
            _isFlushing = false;
        }
    }
}
