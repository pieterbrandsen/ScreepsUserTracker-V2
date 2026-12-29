using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Text;
using UserTrackerShared;
using UserTrackerShared.Helpers;
using UserTrackerShared.Models;
using UserTrackerShared.Models.ScreepsAPI;
using UserTrackerShared.States;
using JsonSerializer = Newtonsoft.Json.JsonSerializer;

namespace UserTrackerShared.Utilities
{
    public static class JsonConvertHelper
    {
        public static async Task<T?> ReadAndConvertStream<T>(HttpContent httpContent)
        {
            using Stream responseStream = await httpContent.ReadAsStreamAsync().ConfigureAwait(false);
            using StreamReader reader = new(responseStream);
            using JsonTextReader jsonReader = new(reader);

            JsonSerializer serializer = new();
            return serializer.Deserialize<T>(jsonReader);
        }
    }
    public static class ScreepsAPI
    {
        private static readonly Serilog.ILogger _logger = Logger.GetLogger(LogCategory.ScreepsAPI);
        private static readonly Serilog.ILogger _leaderboardLogger = Logger.GetLogger(LogCategory.Leaderboard);
        private static readonly Dictionary<string, SemaphoreSlim> _pathThrottlers = new();
        private static readonly object _throttlerLock = new();
        // Lazy so it is built after the config is read rather than at type load, which is what
        // lets the limit come from configuration at all.
        private static readonly Lazy<SemaphoreSlim> _historyRequestThrottlerLazy =
            new(() => new SemaphoreSlim(ConfigSettingsState.HistoryRequestConcurrency));
        private static SemaphoreSlim _historyRequestThrottler => _historyRequestThrottlerLazy.Value;

        private static readonly HttpClient _normalHttpClient = new(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        private static readonly HttpClient _filesHttpClient = new(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        })
        {
            Timeout = TimeSpan.FromSeconds(60)
        };

        private static SemaphoreSlim GetThrottlerForPath(string path)
        {
            var pathWithoutQuery = path.Split('?')[0];

            lock (_throttlerLock)
            {
                if (!_pathThrottlers.TryGetValue(pathWithoutQuery, out var throttler))
                {
                    throttler = new SemaphoreSlim(1);
                    _pathThrottlers[pathWithoutQuery] = throttler;
                }
                return throttler;
            }
        }

        private static async Task<(HttpResponseMessage? response, int retryCount)> ThrottledRequestAsync(HttpRequestMessage request, string path)
        {
            var throttler = GetThrottlerForPath(path);
            await throttler.WaitAsync();
            try
            {
                const int maxRetries = 10;
                const int delayMs = 250;

                await Task.Delay(delayMs);
                for (var retryCount = 0; retryCount < maxRetries; retryCount++)
                {
                    if (retryCount > 0)
                    {
                        await Task.Delay(retryCount * delayMs);
                    }

                    try
                    {
                        using var clonedRequest = await CloneHttpRequestMessageAsync(request);
                        var response = await _normalHttpClient.SendAsync(clonedRequest);
                        _logger.Information($"Request to {request.RequestUri} returned status code {(int)response.StatusCode} on attempt {retryCount + 1}");
                        if (response.IsSuccessStatusCode)
                            return (response, retryCount);

                        if (response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500)
                        {
                            return (response, retryCount);
                        }

                        response.Dispose();
                    }
                    catch (Exception ex) when (retryCount < maxRetries - 1)
                    {
                        _logger.Warning(ex, "Request to {RequestUri} failed on attempt {Attempt}/{MaxAttempts}", request.RequestUri, retryCount + 1, maxRetries);
                    }
                }
                _logger.Warning("Request to {RequestUri} failed after {MaxAttempts} attempts", request.RequestUri, maxRetries);
                return (null, maxRetries);
            }
            finally
            {
                throttler.Release();
            }
        }

        private static async Task<HttpRequestMessage> CloneHttpRequestMessageAsync(HttpRequestMessage request)
        {
            var clone = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version
            };

            foreach (var header in request.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (request.Content != null)
            {
                var contentBytes = await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                clone.Content = new ByteArrayContent(contentBytes);

                foreach (var header in request.Content.Headers)
                {
                    clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            return clone;
        }

        private static async Task<HttpResponseMessage?> GetHistoryFileAsync(string requestUrl)
        {
            // Most rooms have no history file for most windows, and this server answers that with
            // HTTP 500 - which this loop cannot tell from a real fault, so it retries. With 500ms
            // growing to 2000ms that was five seconds of waiting per absent room, and since every
            // room is asked every window, the whole cycle waited for it: measured at 5.4s per
            // cycle for 484 rooms while a single request answers in 1.2ms.
            //
            // The long delays are a rate-limit policy, which is right for the public API and wrong
            // for a private server reading its own SQLite. Same five attempts, so nothing that
            // used to be recovered is given up on sooner in substance, but the waiting is scaled
            // to what it is actually waiting for.
            const int maxAttempts = 5;
            const int initialDelayMs = 25;

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    await _historyRequestThrottler.WaitAsync();
                    HttpResponseMessage response;
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
                        response = await _filesHttpClient.SendAsync(request);
                    }
                    finally
                    {
                        _historyRequestThrottler.Release();
                    }

                    // On a stock history mod a plain 500 is "no record for this room and window",
                    // which is the answer for most rooms most of the time and cannot be improved by
                    // asking again. Retrying it turned 484 rooms into ~2200 requests every cycle,
                    // and that load lands on the same process that runs the game: tick time went
                    // 205ms -> 336ms while the retries were in flight.
                    //
                    // On a mod that reports each case separately a 500 is a genuine read failure
                    // instead - but it is still returned straight away rather than retried here.
                    // Asking again inside the request would reintroduce that cost on every stock
                    // server, and the caller already has a better place to retry from: the status
                    // is classified in HistoryResponse and a failure is queued for a later cycle.
                    //
                    // 502/503/504, 429 and connection failures are still retried here - those are a
                    // server that is unwell or restarting, where asking again is the whole point.
                    // 425 "not written yet" is below 500, so it returns immediately and is queued
                    // by the caller, which is what it is for.
                    var noRecordForThisWindow = response.StatusCode == HttpStatusCode.InternalServerError;
                    if (response.IsSuccessStatusCode || noRecordForThisWindow || ((int)response.StatusCode < 500 && response.StatusCode != HttpStatusCode.TooManyRequests) || attempt == maxAttempts)
                    {
                        return response;
                    }

                    response.Dispose();
                }
                catch (Exception ex) when (attempt < maxAttempts)
                {
                    _logger.Warning(ex, "History request to {RequestUrl} failed on attempt {Attempt}/{MaxAttempts}", requestUrl, attempt, maxAttempts);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, requestUrl);
                    return null;
                }

                // 25, 50, 100, 200ms - 375ms in total against the old 5000ms.
                await Task.Delay(initialDelayMs * (1 << (attempt - 1)));
            }

            return null;
        }

        public static string ScreepsAPIUrl => ConfigSettingsState.ScreepsHttpsUrl;
        public static string ScreepsAPIPrefix => ConfigSettingsState.ScreepsHttpsPrefix;
        public static string ScreepsAPIHTTPUrl => ConfigSettingsState.ScreepsHttpUrl;
        public static string ScreepsAPIToken => ConfigSettingsState.ScreepsToken;

        private static async Task<(T? Result, HttpStatusCode Status)> ExecuteRequestAsync<T>(HttpMethod method, string path, StringContent? httpContent = null, bool isHistoryRequest = false)
        {
            string reqUrl;
            if (isHistoryRequest)
            {
                reqUrl = ScreepsAPIHTTPUrl + path;
            }
            else if (!path.StartsWith("/auth"))
            {
                reqUrl = $"{ScreepsAPIUrl}{ScreepsAPIPrefix}{path}";
            }
            else
            {
                reqUrl = ScreepsAPIUrl + path;
            }

            if (method == HttpMethod.Post && httpContent == null)
            {
                throw new ArgumentNullException(nameof(httpContent));
            }

            try
            {
                HttpResponseMessage? response = null;
                if (isHistoryRequest)
                {
                    response = await GetHistoryFileAsync(reqUrl);
                }
                else
                {
                    using var request = new HttpRequestMessage()
                    {
                        RequestUri = new Uri(reqUrl),
                        Method = method,
                    };
                    if (httpContent != null)
                    {
                        request.Content = httpContent;
                    }

                    request.Headers.Add("X-Token", ScreepsAPIToken);
                    request.Headers.Add("X-Username", ScreepsAPIToken);
                    (response, _) = await ThrottledRequestAsync(request, path);
                }

                if (response == null)
                {
                    return (default, HttpStatusCode.InternalServerError);
                }

                using (response)
                {
                    if (response.IsSuccessStatusCode)
                    {
                        var result = await JsonConvertHelper.ReadAndConvertStream<T>(response.Content);
                        return (result, response.StatusCode);
                    }

                    return (default, response.StatusCode);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, reqUrl);
                return (default, HttpStatusCode.InternalServerError);
            }
        }

        public static async Task<SignInResponse?> SignIn(string username, string password)
        {
            var path = $"/api/auth/signin?email={username}&password={password}";
            var body = new StringContent("", Encoding.UTF8, "application/json");

            var (Result, _) = await ExecuteRequestAsync<SignInResponse>(HttpMethod.Post, path, body);
            return Result;
        }

        public static async Task<TimeResponse?> GetTimeOfShard(string shard)
        {
            var path = $"/api/game/time?shard={shard}";

            var (Result, _) = await ExecuteRequestAsync<TimeResponse>(HttpMethod.Get, path);
            return Result;
        }

        public static async Task<SeasonsReponse?> GetSeasons()
        {
            var path = $"/api/leaderboard/seasons";

            var (Result, _) = await ExecuteRequestAsync<SeasonsReponse>(HttpMethod.Get, path);
            return Result;
        }

        private static async Task<SeasonListResponse?> GetCurrentSeasonLeaderboard(string mode, string season, int offset, int limit)
        {
            var path = $"/api/leaderboard/list?limit={limit}&mode={mode}&offset={offset}&season={season}";

            var (Result, _) = await ExecuteRequestAsync<SeasonListResponse>(HttpMethod.Get, path);
            return Result;
        }

        private static async Task<ScoreListResponse?> GetCurrentScoreLeaderboard(int offset, int limit)
        {
            var path = $"/api/scoreboard/list?limit={limit}&offset={offset}";

            var (Result, _) = await ExecuteRequestAsync<ScoreListResponse>(HttpMethod.Get, path);
            return Result;
        }

        private static async Task<(List<SeasonListItem> gcl, List<SeasonListItem> power, List<SeasonListItem> score)> GetSeasonLeaderboardData(string season, string lastSeason)
        {
            var gclLeaderboardList = new List<SeasonListItem>();
            var powerLeaderboardList = new List<SeasonListItem>();
            var scoreLeaderboardList = new List<SeasonListItem>();

            _leaderboardLogger.Information($"Starting leaderboard fetch for season {season}");
            int offset = 0;
            int limit = 20;
            int iterationCount = 0;
            while (true)
            {
                var gclListResponse = await GetCurrentSeasonLeaderboard("world", season, offset, limit);
                var powerListResponse = await GetCurrentSeasonLeaderboard("power", season, offset, limit);
                ScoreListResponse? scoreListResponse = null;
                if (season == lastSeason && ConfigSettingsState.ScreepsShardName == "shardSeason")
                {
                    scoreListResponse = await GetCurrentScoreLeaderboard(offset, limit);
                }

                var didSomething = false;
                if (gclListResponse != null && gclListResponse.List.Count > 0)
                {
                    gclLeaderboardList.AddRange(gclListResponse.List);
                    didSomething = true;
                }
                if (powerListResponse != null && powerListResponse.List.Count > 0)
                {
                    powerLeaderboardList.AddRange(powerListResponse.List);
                    didSomething = true;
                }
                if (scoreListResponse != null && scoreListResponse.Users.Count > 0)
                {
                    var scoreItems = scoreListResponse.Users.Select(user => new SeasonListItem
                    {
                        Type = "score",
                        Id = $"{season}_{user.Username}",
                        Season = season,
                        UserName = user.Username,
                        Score = user.Score,
                        Rank = user.ScoreRank,
                        Timestamp = DateTime.UtcNow
                    }).ToList();
                    scoreLeaderboardList.AddRange(scoreItems);
                    didSomething = true;
                }
                if (!didSomething) break;
                offset += limit;
                iterationCount++;
            }

            _leaderboardLogger.Information($"Leaderboard completed for {season}: {iterationCount} total iterations, {gclLeaderboardList.Count} GCL items, {powerLeaderboardList.Count} power items");
            return (gclLeaderboardList.OrderBy(s => s.Rank).ToList(), powerLeaderboardList.OrderBy(s => s.Rank).ToList(), scoreLeaderboardList.OrderBy(s => s.Rank).ToList());
        }

        public static async Task<(List<SeasonListItem> gcl, List<SeasonListItem> power, List<SeasonListItem> score)> GetCurrentSeasonLeaderboard()
        {
            var season = DateTime.Now.ToString("yyyy-MM");
            return await GetSeasonLeaderboardData(season, season);
        }

        public static async Task<Dictionary<string, (List<SeasonListItem> gcl, List<SeasonListItem> power, List<SeasonListItem> score)>> GetAllSeasonsLeaderboard()
        {
            var leaderboardsList = new Dictionary<string, (List<SeasonListItem> gcl, List<SeasonListItem> power, List<SeasonListItem> score)>();

            var lastSeasonEmpty = false;
            var lastSeason = DateTime.Now.ToString("yyyy-MM");
            var season = DateTime.Now.ToString("yyyy-MM");
            while (!lastSeasonEmpty)
            {
                var (gclLeaderboardList, powerLeaderboardList, scoreLeaderboardList) = await GetSeasonLeaderboardData(season, lastSeason);

                if (gclLeaderboardList.Count + powerLeaderboardList.Count + scoreLeaderboardList.Count == 0)
                {
                    lastSeasonEmpty = true;
                }
                else
                {
                    leaderboardsList.Add(season, (gclLeaderboardList, powerLeaderboardList, scoreLeaderboardList));
                    season = DateTime.Parse(season, CultureInfo.InvariantCulture).AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
                }
            }

            return leaderboardsList;
        }

        public static async Task<SeasonListResponse?> GetLeaderboardsOfUser(string mode, string username)
        {
            var path = $"/api/leaderboard/find?mode={mode}&username={username}";

            var (Result, _) = await ExecuteRequestAsync<SeasonListResponse>(HttpMethod.Get, path);
            return Result;
        }

        public static async Task<ScreepsUser?> GetUser(string userId)
        {
            if (int.TryParse(userId, out _))
            {
                return null;
            }
            var path = $"/api/user/find?id={userId}";

            var (Result, Status) = await ExecuteRequestAsync<GetUserResponse>(HttpMethod.Get, path);
            return Status == HttpStatusCode.OK && Result?.Ok == 1 ? Result.User : null;
        }

        public static async Task<(JObject? Result, HttpStatusCode Status)> GetHistory(string shard, string room, long tick)
        {
            var path = !ConfigSettingsState.ScreepsIsPrivateServer ? $"/room-history/{shard}/{room}/{tick}.json" : $"/room-history?room={room}&time={tick}";
            return await ExecuteRequestAsync<JObject>(HttpMethod.Get, path, isHistoryRequest: true);
        }

        public static async Task<AdminUtilsResponse?> GetAdminUtilsStats()
        {
            var path = "/stats";

            var (Result, _) = await ExecuteRequestAsync<AdminUtilsResponse>(HttpMethod.Get, path);
            return Result;
        }

        public static async Task<MapStatsResponse?> GetMapStats(List<string> rooms, string shard, string statName)
        {
            var path = $"/api/game/map-stats";
            var content = new Dictionary<string, object>()
            {
                { "rooms", rooms },
                { "statName", statName },
                { "shard", shard }
            };
            var jsonString = JsonConvert.SerializeObject(content);
            var body = new StringContent(jsonString, Encoding.UTF8, "application/json");

            var (Result, _) = await ExecuteRequestAsync<MapStatsResponse>(HttpMethod.Post, path, body);
            if (Result != null)
            {
                Result.Rooms = Result.Rooms.Where(s => s.Value.Status != "out of borders").ToDictionary();
            }
            return Result;
        }

        private static async Task<MapStatsResponse?> GetAllMapsStatsOfDirection(
            string shard,
            string statName,
            bool isNorth,
            bool isEast,
            int startIndex,
            MapStatsResponse? mapStatsResponse = null)
        {
            mapStatsResponse ??= new MapStatsResponse();

            HashSet<string> rooms = [];
            int layerSize = 10;

            int min = startIndex;
            int max = startIndex + layerSize;

            // Corner
            for (int x = min; x < max; x++)
            {
                for (int y = min; y < max; y++)
                {
                    rooms.Add($"{(isEast ? 'E' : 'W')}{x}{(isNorth ? 'N' : 'S')}{y}");
                }
            }
            for (int x = min; x < max; x++)
            {
                for (int y = 0; y < max; y++)
                {
                    rooms.Add($"{(isEast ? 'E' : 'W')}{x}{(isNorth ? 'N' : 'S')}{y}");
                }
            }
            for (int x = 0; x < max; x++)
            {
                for (int y = min; y < max; y++)
                {
                    rooms.Add($"{(isEast ? 'E' : 'W')}{x}{(isNorth ? 'N' : 'S')}{y}");
                }
            }

            var anySucceeded = false;

            for (int i = 0; i < rooms.Count; i += 500)
            {
                var roomsPart = rooms.Skip(i).Take(500).ToList();

                var mapStats = await GetMapStats(roomsPart, shard, statName);
                if (mapStats != null && mapStats.Rooms.Count > 0)
                {
                    anySucceeded = true;
                    mapStatsResponse.Rooms = mapStatsResponse.Rooms.Concat(mapStats.Rooms).ToDictionary();
                    mapStatsResponse.Users = mapStatsResponse.Users
                        .Concat(mapStats.Users.Where(user => !mapStatsResponse.Users.ContainsKey(user.Key)))
                        .ToDictionary();
                }
            }

            if (!anySucceeded)
            {
                return mapStatsResponse;
            }

            return await GetAllMapsStatsOfDirection(shard, statName, isNorth, isEast, startIndex + layerSize, mapStatsResponse);
        }

        public static async Task<MapStatsResponse> GetAllMapStats(string shard, string statName)
        {
            MapStatsResponse mapStatsResponse = new();


            // N & E
            var data = await GetAllMapsStatsOfDirection(shard, statName, true, true, 0);
            if (data != null)
            {
                mapStatsResponse.Rooms = mapStatsResponse.Rooms
                    .Concat(data.Rooms.Where(room => !mapStatsResponse.Rooms.ContainsKey(room.Key)))
                    .ToDictionary();
                mapStatsResponse.Users = mapStatsResponse.Users
                    .Concat(data.Users.Where(user => !mapStatsResponse.Users.ContainsKey(user.Key)))
                    .ToDictionary();
            }
            //// S & E
            data = await GetAllMapsStatsOfDirection(shard, statName, false, true, 0);
            if (data != null)
            {
                mapStatsResponse.Rooms = mapStatsResponse.Rooms
                    .Concat(data.Rooms.Where(room => !mapStatsResponse.Rooms.ContainsKey(room.Key)))
                    .ToDictionary();
                mapStatsResponse.Users = mapStatsResponse.Users
                    .Concat(data.Users.Where(user => !mapStatsResponse.Users.ContainsKey(user.Key)))
                    .ToDictionary();
            }

            //// N & E
            data = await GetAllMapsStatsOfDirection(shard, statName, true, false, 0);
            if (data != null)
            {
                mapStatsResponse.Rooms = mapStatsResponse.Rooms
                    .Concat(data.Rooms.Where(room => !mapStatsResponse.Rooms.ContainsKey(room.Key)))
                    .ToDictionary();
                mapStatsResponse.Users = mapStatsResponse.Users
                    .Concat(data.Users.Where(user => !mapStatsResponse.Users.ContainsKey(user.Key)))
                    .ToDictionary();
            }
            //// S & W
            data = await GetAllMapsStatsOfDirection(shard, statName, false, false, 0);
            if (data != null)
            {
                mapStatsResponse.Rooms = mapStatsResponse.Rooms
                    .Concat(data.Rooms.Where(room => !mapStatsResponse.Rooms.ContainsKey(room.Key)))
                    .ToDictionary();
                mapStatsResponse.Users = mapStatsResponse.Users
                    .Concat(data.Users.Where(user => !mapStatsResponse.Users.ContainsKey(user.Key)))
                    .ToDictionary();
            }

            return mapStatsResponse;
        }
    }
}
