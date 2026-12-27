using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.UI;

/// <summary>The window process's connection to the engine's local web server (127.0.0.1, token-protected).</summary>
internal sealed class EngineClient : IDisposable
{
    private readonly HttpClient _http;
    public string BaseUrl { get; }
    public string Token { get; }

    public EngineClient(int port, string token)
    {
        BaseUrl = $"http://127.0.0.1:{port}";
        Token = token;
        _http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.Add("X-TA-Token", token);
    }

    public string Url(string page = "index.html", string hash = "") => $"{BaseUrl}/{page}?t={Token}{hash}";

    public sealed record TopApp(string Name, double Rate);
    public sealed record Status(double Up, double Down, bool Paused, string Mode, bool Demo, bool Elevated, int Pid, List<TopApp> Top,
        string? Role = null, string? Shared = null, string? Pairing = null, bool UpdateCard = false);

    /// <summary>Companion window actions (pair, stopPairing, allowChanges, remove).</summary>
    public async Task Companion(string action)
    {
        using var body = new StringContent(JsonSerializer.Serialize(new { action }), Encoding.UTF8, "application/json");
        using var r = await _http.PostAsync("/api/companion", body);
    }
    /// <summary>Tells the engine about the update's Setup: started (with its process ID), closing, declined or failed.</summary>
    public async Task UpdateResult(string result, string? detail = null, int pid = 0)
    {
        using var body = new StringContent(JsonSerializer.Serialize(new { action = "setupResult", result, detail, pid }), Encoding.UTF8, "application/json");
        using var r = await _http.PostAsync("/api/update", body);
    }

    /// <summary>Tells the engine the window opened on the Updates card after an update.</summary>
    public async Task UpdateCardShown()
    {
        using var body = new StringContent(JsonSerializer.Serialize(new { action = "shown" }), Encoding.UTF8, "application/json");
        using var r = await _http.PostAsync("/api/update", body);
    }

    public sealed record PollResult(long Seq, List<JsonElement> Cmds, Status Status);

    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web);

    public async Task<PollResult> Poll(long since, int waitMs, CancellationToken ct) =>
        (await _http.GetFromJsonAsync<PollResult>($"/api/ui/poll?since={since}&wait={waitMs}", Opts, ct))!;

    public async Task<AppSettings> GetSettings(CancellationToken ct = default) =>
        (await _http.GetFromJsonAsync<AppSettings>("/api/settings", AppSettings.JsonOpts, ct))!;

    /// <summary>The engine's part of the summary in a saved log.</summary>
    public async Task<List<LogFact>> LogFacts()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return (await _http.GetFromJsonAsync<List<LogFact>>("/api/logs/facts", Opts, cts.Token))!;
    }

    /// <summary>Merges <paramref name="patch"/> into the engine's settings and returns the result.</summary>
    public async Task<AppSettings?> PatchSettings(object patch)
    {
        using var body = new StringContent(JsonSerializer.Serialize(patch, AppSettings.JsonOpts), Encoding.UTF8, "application/json");
        using var r = await _http.PostAsync("/api/settings", body);
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<AppSettings>(AppSettings.JsonOpts);
    }

    /// <summary>
    /// Runs an engine action; on a paired PC when device is set (the engine passes it on). Returns null when it was
    /// done, else the reason it wasn't (for example the paired PC only allows viewing, or is offline).
    /// </summary>
    public async Task<string?> Action(string name, Dictionary<string, string>? args = null, string? device = null)
    {
        var o = new Dictionary<string, string> { ["action"] = name };
        if (args != null) foreach (var (k, v) in args) o[k] = v;
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/action")
        {
            Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(device)) req.Headers.Add("X-RNW-Device", device);
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return null;
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) return m.GetString();
        }
        catch { }
        return $"{(int)r.StatusCode} {r.ReasonPhrase}";
    }

    /// <summary>Waits until the engine answers (it may still be starting).</summary>
    public async Task<AppSettings?> WaitForEngine(TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            try { return await GetSettings(); } catch { await Task.Delay(300); }
        }
        return null;
    }

    public void Dispose() => _http.Dispose();
}
