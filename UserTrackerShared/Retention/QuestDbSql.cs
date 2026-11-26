using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UserTrackerShared.Retention;

public sealed class QuestDbSqlException : Exception
{
    public QuestDbSqlException(string message) : base(message) { }
}

/// <summary>The SQL surface the retention job needs, so its decisions can be tested against a fake.</summary>
public interface IQuestDbSql
{
    /// <summary>Runs one statement and returns its rows (empty for DDL and inserts). Throws on any error.</summary>
    Task<IReadOnlyList<JArray>> ExecAsync(string sql, CancellationToken token);
}

/// <summary>QuestDB's HTTP /exec endpoint with Basic Auth, the same one the tracker's other reads use.</summary>
public sealed class QuestDbHttpSql : IQuestDbSql
{
    private readonly HttpClient _client;
    private readonly string _baseUrl;
    private readonly AuthenticationHeaderValue? _auth;

    public QuestDbHttpSql(string host, int httpPort, string user, string password, TimeSpan timeout)
    {
        _client = new HttpClient { Timeout = timeout };
        _baseUrl = $"http://{host}:{httpPort}/exec?query=";
        if (!string.IsNullOrEmpty(user))
        {
            _auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        }
    }

    public async Task<IReadOnlyList<JArray>> ExecAsync(string sql, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + Uri.EscapeDataString(sql));
        request.Headers.Authorization = _auth;
        using var response = await _client.SendAsync(request, token);
        var body = await response.Content.ReadAsStringAsync(token);

        JObject json;
        try
        {
            // Timestamps stay strings: Newtonsoft's date parsing would shift them into local time.
            using var reader = new JsonTextReader(new StringReader(body)) { DateParseHandling = DateParseHandling.None };
            json = JObject.Load(reader);
        }
        catch (JsonException)
        {
            throw new QuestDbSqlException($"QuestDB returned HTTP {(int)response.StatusCode} with a non-JSON body: {Truncate(body)}");
        }

        if (json["error"] is JToken error)
        {
            throw new QuestDbSqlException($"{error} (query: {Truncate(sql)})");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new QuestDbSqlException($"QuestDB returned HTTP {(int)response.StatusCode}: {Truncate(body)}");
        }

        return (json["dataset"] as JArray)?.OfType<JArray>().ToList() ?? new List<JArray>();
    }

    private static string Truncate(string value) => value.Length <= 300 ? value : value[..300] + "...";
}
