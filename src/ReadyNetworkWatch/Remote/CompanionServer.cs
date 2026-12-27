using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using ReadyNetworkWatch.Core;
using ReadyNetworkWatch.Web;

namespace ReadyNetworkWatch.Remote;

/// <summary>
/// The companion's side of remote viewing. It listens on the local network (HTTPS, port 47820) and answers:
///  • /rnw/pair    — once, with the 6-digit code shown in the companion window; hands the main app a secret key;
///  • /rnw/status  — health, new alerts and this month's internet use, for the main app's PC list;
///  • /rnw/api/... — the same API the dashboard uses, relayed to this PC's own local server. Looking is always
///                   allowed; anything that changes this PC (blocking, excluding, pausing, settings) only when the
///                   user turned on "Allow changes from paired PCs" here;
///  • /rnw/geo/... — the main app sends its location database, so a companion never downloads one itself.
/// Only addresses on the local network are answered, and the Windows Firewall rule allows the local subnet only.
/// </summary>
public sealed class CompanionServer : IAsyncDisposable
{
    private static readonly HashSet<string> ReadPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/meta", "/api/live", "/api/flows", "/api/host", "/api/report", "/api/app", "/api/alerts", "/api/export.csv",
        "/api/icon", "/api/dns", "/api/settings", "/api/threats", "/api/search", "/api/network", "/api/speedtest",
    };
    /// <summary>Speed tests change nothing here (the "receive a test" listener closes itself after 15 minutes).</summary>
    private static readonly HashSet<string> FreePosts = new(StringComparer.OrdinalIgnoreCase)
        { "/api/speedtest/start", "/api/speedtest/cancel", "/api/speedtest/receiver" };
    private static readonly HashSet<string> FreeActions = new(StringComparer.Ordinal) { "speedConsent" };
    private static readonly HashSet<string> ChangeActions = new(StringComparer.Ordinal)
        { "pause", "resume", "resetSession", "blockApp", "blockIp", "unblock", "exclude", "unexclude", "watch", "unwatch" };
    /// <summary>Settings that belong to this PC. Appearance, the widget, notifications and the data allowance are the main app's.</summary>
    private static readonly HashSet<string> RemoteSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "hideLoopback", "reverseDns", "minuteRetentionDays", "hourRetentionDays", "uploadAlertMbPerMin",
        "alertNewApps", "alertNewCountries", "alertInbound", "alertUnsigned", "threats",
    };

    private readonly TrafficEngine _engine;
    private readonly WebServer _web;
    private readonly UiChannel _ui;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly CompanionData _data;
    private WebApplication? _app;
    private HttpClient? _local;
    private X509Certificate2? _cert;
    private string? _code;
    private DateTime _codeUntil;
    private int _attempts;
    private DateTime _lastSave = DateTime.MinValue;

    public int Port { get; private set; }
    public bool Listening { get; private set; }
    public string? Error { get; private set; }
    public string? Firewall { get; private set; }     // ok | added | missing | demo
    public string Id => _data.Id;
    private static string Machine => AppRole.MachineName;

    public CompanionServer(TrafficEngine engine, WebServer web, UiChannel ui)
    {
        _engine = engine;
        _web = web;
        _ui = ui;
        _data = RemoteConst.LoadJson<CompanionData>(CompanionData.FilePath);
        if (string.IsNullOrEmpty(_data.Id)) { _data.Id = Guid.NewGuid().ToString("N"); Save(); }
    }

    /// <summary>The PCs that can see this one, for the tray tooltip ("DESKTOP, OFFICE").</summary>
    public string SharedWith { get { lock (_gate) return string.Join(", ", _data.Mains.Select(m => m.Name)); } }

    public async Task StartAsync()
    {
        _local = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromMinutes(2) };
        _local.DefaultRequestHeaders.Add("X-TA-Token", _web.Token);
        if (!_engine.Demo && _engine.Elevated) EnsureFirewallRule();
        else Firewall = _engine.Demo ? "demo" : "unknown";
        try
        {
            _cert = CompanionCert.LoadOrCreate();
            _app = Build(RemoteConst.Port);
            await _app.StartAsync();
            Port = RemoteConst.Port;
            Listening = true;
            Log.Info($"Companion: listening on port {Port} ({(_engine.Demo ? "this PC only (demo)" : "local network")})");
        }
        catch (Exception ex)
        {
            Error = ex is IOException ? $"Port {RemoteConst.Port} is in use by another program." : ex.Message;
            Log.Error("Companion: could not start listening", ex);
        }
        _ = Task.Run(DiscoveryLoop);
    }

    private WebApplication Build(int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
            // The demo answers this PC only, so trying it never asks Windows Firewall for a new exception.
            if (_engine.Demo) o.Listen(IPAddress.Loopback, port, l => l.UseHttps(_cert!));
            else o.ListenAnyIP(port, l => l.UseHttps(_cert!));
        });
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip == null || !RemoteConst.IsLocalNetwork(ip)) { ctx.Response.StatusCode = 403; return; }
            if (ctx.Request.Path.StartsWithSegments("/rnw/geo") && ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f)
                f.MaxRequestBodySize = 512L * 1024 * 1024;
            ctx.Response.Headers.CacheControl = "no-store";
            await next();
        });
        // Two parameters, so this binds as a minimal-API handler whose IResult is written (a lone HttpContext parameter
        // would make it a RequestDelegate and the reply would be empty).
        app.MapPost("/rnw/pair", (HttpContext ctx, CancellationToken _) => Pair(ctx));
        app.MapGet("/rnw/status", Status);
        app.MapPost("/rnw/unpair", (HttpContext ctx) =>
        {
            if (Authenticate(ctx) is not { } m) return Results.StatusCode(401);
            lock (_gate) { _data.Mains.RemoveAll(x => x.Id == m.Id); Save(); }
            Log.Info($"Companion: {PrivacyMask.Pc(m.Name)} removed itself");
            return Results.Json(new { ok = true });
        });
        app.MapPut("/rnw/geo/{which}", Geo);
        app.Map("/rnw/api/{**rest}", Relay);
        return app;
    }

    // ------------------------------------------------------------------ pairing

    /// <summary>Shows a new 6-digit code for 10 minutes. Returns it.</summary>
    public string StartPairing()
    {
        lock (_gate)
        {
            _code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _codeUntil = DateTime.UtcNow.AddMinutes(10);
            _attempts = 0;
            return _code;
        }
    }

    public void StopPairing() { lock (_gate) _code = null; }

    /// <summary>The code being shown, while pairing is open (for the tray tooltip).</summary>
    public string? PairingCode { get { lock (_gate) return _code != null && DateTime.UtcNow < _codeUntil ? _code : null; } }

    private async Task<IResult> Pair(HttpContext ctx)
    {
        JsonObject? body;
        try { body = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject; } catch { return Results.BadRequest(); }
        string code = body?["code"]?.ToString().Trim() ?? "", id = body?["id"]?.ToString() ?? "", name = Clean(body?["name"]?.ToString(), 40);
        string key;
        lock (_gate)
        {
            if (_code == null || DateTime.UtcNow > _codeUntil)
                return Fail($"{Machine} isn't waiting to pair. On {Machine}, open Ready Network Watch Companion and click “Pair with a PC” to get a code.");
            if (++_attempts > 5)
            {
                _code = null;
                return Fail($"Too many wrong codes. On {Machine}, click “Pair with a PC” again for a new code.");
            }
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(code.PadRight(6)), Encoding.ASCII.GetBytes(_code)))
                return Fail($"That code isn't right. Check the code shown on {Machine} ({Math.Max(0, 5 - _attempts)} {(5 - _attempts == 1 ? "try" : "tries")} left).");
            if (id.Length is < 8 or > 64 || !id.All(char.IsAsciiLetterOrDigit))
                return Fail("The other PC sent an invalid pairing request. Update Ready Network Watch on it.");
            _code = null;
            key = RemoteConst.NewKey();
            _data.Mains.RemoveAll(m => m.Id == id);
            _data.Mains.Add(new PairedMain
            {
                Id = id, Name = name.Length > 0 ? name : "Another PC", KeyHash = RemoteConst.KeyHash(key),
                PairedAt = NetUtil.NowMs(), LastSeen = NetUtil.NowMs(), LastAddress = ctx.Connection.RemoteIpAddress?.ToString(),
            });
            Save();
        }
        Log.Info($"Companion: paired with {PrivacyMask.Pc(name)} ({PrivacyMask.Pc(ctx.Connection.RemoteIpAddress?.ToString())})");
        // Always tell the person at this PC: someone can now see its traffic.
        _ui.Post("alert", new JsonObject
        {
            ["title"] = $"{name} can now see this PC's network traffic",
            ["detail"] = "It was paired with Ready Network Watch Companion. Open the companion window to remove it.",
            ["severity"] = "warning",
        });
        return Results.Json(new { ok = true, id = _data.Id, name = Machine, key, version = WebServer.AppVersion });

        static IResult Fail(string message) => Results.Json(new { ok = false, message }, statusCode: 403);
    }

    private static string Clean(string? s, int max)
    {
        var t = new string((s ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return t.Length > max ? t[..max] : t;
    }

    // ------------------------------------------------------------------ authenticated requests

    private PairedMain? Authenticate(HttpContext ctx)
    {
        var h = ctx.Request.Headers.Authorization.ToString();
        if (!h.StartsWith("Bearer ", StringComparison.Ordinal)) return null;
        byte[] hash;
        try { hash = Convert.FromHexString(RemoteConst.KeyHash(h[7..].Trim())); } catch { return null; }
        lock (_gate)
        {
            foreach (var m in _data.Mains)
            {
                byte[] stored;
                try { stored = Convert.FromHexString(m.KeyHash); } catch { continue; }
                if (!CryptographicOperations.FixedTimeEquals(hash, stored)) continue;
                m.LastSeen = NetUtil.NowMs();
                m.LastAddress = ctx.Connection.RemoteIpAddress?.ToString();
                if (DateTime.UtcNow - _lastSave > TimeSpan.FromMinutes(1)) Save();
                return m;
            }
        }
        return null;
    }

    private IResult Status(HttpContext ctx)
    {
        if (Authenticate(ctx) == null) return Results.StatusCode(401);
        var e = _engine;
        long from = long.TryParse(ctx.Request.Query["from"], out var f) && f > 0
            ? f : new DateTimeOffset(TrafficEngine.UsageCycle(DateTime.Now, e.Settings.UsageCycleDay).start).ToUnixTimeMilliseconds();
        long used = 0;
        try { used = e.Store.InternetByHour(from / 3_600_000).Sum(r => r.sent + r.recv); } catch (Exception ex) { Log.Warn("Companion usage: " + ex.Message); }
        var alerts = e.Store.GetAlerts(0, long.MaxValue, 40).OrderBy(a => a.Id)
            .Select(a => new { id = a.Id, time = a.Time, kind = a.Kind, severity = a.Severity, title = a.Title, detail = a.Detail }).ToList();
        var (up, down) = e.Rates();
        return Results.Json(new
        {
            id = _data.Id, name = Machine, version = WebServer.AppVersion, allowChanges = _data.AllowChanges,
            paused = e.Paused, mode = e.Mode, elevated = e.Elevated, demo = e.Demo,
            usage = new { used, from }, alerts, rate = new { up, down },
            geo = new { edition = e.Geo.HasCity ? e.Geo.Edition : null, city = e.Geo.HasCity, asn = e.Geo.HasAsn, status = e.Geo.Status },
            now = NetUtil.NowMs(),
        });
    }

    /// <summary>Receives the location database from the main app ("asn", then "city").</summary>
    private async Task<IResult> Geo(HttpContext ctx, string which)
    {
        if (Authenticate(ctx) is not { } m) return Results.StatusCode(401);
        if (which is not ("city" or "asn")) return Results.NotFound();
        var edition = ctx.Request.Query["edition"].ToString();
        try
        {
            await _engine.Geo.InstallAsync(which, ctx.Request.Body, edition.Length == 7 ? edition : null, ctx.RequestAborted);
            Log.Info($"Companion: received the location database ({which}, {edition}) from {PrivacyMask.Pc(m.Name)}");
            return Results.Json(new { ok = true });
        }
        catch (Exception ex)
        {
            Log.Error("Companion: receiving the location database failed", ex);
            return Results.Json(new { ok = false, message = ex.Message }, statusCode: 500);
        }
    }

    /// <summary>Passes a dashboard request on to this PC's own local server, if paired PCs may make it.</summary>
    private async Task Relay(HttpContext ctx)
    {
        if (Authenticate(ctx) is not { } m) { ctx.Response.StatusCode = 401; return; }
        var path = "/api/" + (ctx.Request.RouteValues["rest"]?.ToString() ?? "");
        var method = ctx.Request.Method;
        byte[]? body = null;
        bool change = false;
        if (HttpMethods.IsGet(method))
        {
            if (!ReadPaths.Contains(path)) { ctx.Response.StatusCode = 404; return; }
        }
        else if (HttpMethods.IsPost(method))
        {
            using (var ms = new MemoryStream())
            {
                await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
                body = ms.ToArray();
            }
            if (FreePosts.Contains(path)) { }
            else if (path.Equals("/api/action", StringComparison.OrdinalIgnoreCase))
            {
                string action = "";
                try { action = JsonNode.Parse(body)?["action"]?.ToString() ?? ""; } catch { }
                if (ChangeActions.Contains(action)) change = true;
                else if (!FreeActions.Contains(action))
                {
                    await Deny(ctx, 403, $"That can only be done on {Machine} itself.");
                    return;
                }
            }
            else if (path.Equals("/api/settings", StringComparison.OrdinalIgnoreCase))
            {
                change = true;
                // Keep only this PC's own settings.
                var o = new JsonObject();
                try
                {
                    if (JsonNode.Parse(body) is JsonObject patch)
                        foreach (var (k, v) in patch)
                            if (RemoteSettings.Contains(k)) o[k] = v?.DeepClone();
                }
                catch { }
                body = Encoding.UTF8.GetBytes(o.ToJsonString());
            }
            else if (path.Equals("/api/threats/update", StringComparison.OrdinalIgnoreCase)) change = true;
            else { ctx.Response.StatusCode = 404; return; }
        }
        else { ctx.Response.StatusCode = 405; return; }

        if (change && !_data.AllowChanges)
        {
            await Deny(ctx, 403, $"{Machine} lets paired PCs look, but not make changes. To allow changes from {m.Name}, open Ready Network Watch Companion on {Machine} and turn on “Allow paired PCs to make changes”.", readOnly: true);
            return;
        }

        var query = string.Join("&", ctx.Request.Query.Where(q => q.Key != "pc")
            .SelectMany(q => q.Value.Select(v => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(v ?? "")}")));
        using var req = new HttpRequestMessage(new HttpMethod(method), path + (query.Length > 0 ? "?" + query : ""));
        if (body != null) req.Content = new ByteArrayContent(body) { Headers = { ContentType = new("application/json") } };
        HttpResponseMessage resp;
        try { resp = await _local!.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted); }
        catch (Exception ex) { await Deny(ctx, 502, "The companion's engine didn't answer: " + ex.Message); return; }
        using (resp)
        {
            ctx.Response.StatusCode = (int)resp.StatusCode;
            if (resp.Content.Headers.ContentType is { } ct) ctx.Response.ContentType = ct.ToString();
            if (resp.Content.Headers.ContentDisposition is { } cd) ctx.Response.Headers.ContentDisposition = cd.ToString();
            if (path.Equals("/api/settings", StringComparison.OrdinalIgnoreCase))
            {
                // Never hand out this PC's own access token.
                var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync()) as JsonObject;
                node?.Remove("token");
                await ctx.Response.WriteAsync(node?.ToJsonString() ?? "{}");
                return;
            }
            await resp.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        }
    }

    private static Task Deny(HttpContext ctx, int status, string message, bool readOnly = false)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(new { ok = false, readOnly, message }));
    }

    // ------------------------------------------------------------------ discovery

    /// <summary>Answers "who's there?" broadcasts from the main app on the local network, so it can list this PC.</summary>
    private async Task DiscoveryLoop()
    {
        UdpClient udp;
        try { udp = new UdpClient(new IPEndPoint(_engine.Demo ? IPAddress.Loopback : IPAddress.Any, RemoteConst.DiscoveryPort)); }
        catch (Exception ex) { Log.Warn($"Companion: discovery unavailable (UDP {RemoteConst.DiscoveryPort}): {ex.Message}"); return; }
        using (udp)
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var r = await udp.ReceiveAsync(_cts.Token);
                    if (!RemoteConst.IsLocalNetwork(r.RemoteEndPoint.Address) || Encoding.ASCII.GetString(r.Buffer) != RemoteConst.DiscoverProbe) continue;
                    bool pairing;
                    lock (_gate) pairing = _code != null && DateTime.UtcNow < _codeUntil;
                    var reply = JsonSerializer.SerializeToUtf8Bytes(new { rnw = 1, id = _data.Id, name = Machine, port = Port, version = WebServer.AppVersion, pairing, listening = Listening });
                    await udp.SendAsync(reply, r.RemoteEndPoint, _cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Log.Warn("Companion discovery: " + ex.Message); await Task.Delay(1000); }
            }
        }
    }

    // ------------------------------------------------------------------ firewall, local window

    /// <summary>Lets the local network (only) reach the companion. The installer adds the same rule.</summary>
    private void EnsureFirewallRule()
    {
        try
        {
            var exe = Environment.ProcessPath ?? "";
            var (exists, output) = Core.Firewall.Run($"advfirewall firewall show rule name=\"{RemoteConst.FirewallRule}\" verbose");
            // Both parts (the TCP connection and the UDP "who's there?" port) for this copy of the program.
            if (exists && output.Contains(exe, StringComparison.OrdinalIgnoreCase) && output.Contains(RemoteConst.DiscoveryPort.ToString()))
            { Firewall = "ok"; return; }
            Core.Firewall.Run($"advfirewall firewall delete rule name=\"{RemoteConst.FirewallRule}\"");
            var tcp = Core.Firewall.Run($"advfirewall firewall add rule name=\"{RemoteConst.FirewallRule}\" dir=in action=allow protocol=TCP localport={RemoteConst.Port} remoteip=localsubnet program=\"{exe}\" profile=any enable=yes");
            Core.Firewall.Run($"advfirewall firewall add rule name=\"{RemoteConst.FirewallRule}\" dir=in action=allow protocol=UDP localport={RemoteConst.DiscoveryPort} remoteip=localsubnet program=\"{exe}\" profile=any enable=yes");
            Firewall = tcp.ok ? "added" : "missing";
            Log.Info(tcp.ok ? "Companion: added the firewall rule for the local network" : "Companion: could not add the firewall rule: " + tcp.message);
        }
        catch (Exception ex) { Firewall = "missing"; Log.Error("Companion firewall rule", ex); }
    }

    /// <summary>What the companion window shows.</summary>
    public object LocalStatus()
    {
        lock (_gate)
        {
            if (_code != null && DateTime.UtcNow > _codeUntil) _code = null;
            // Demo mode listens on this PC only, so it shows a sample address rather than the real ones.
            var ips = _engine.Demo
                ? new[] { new { adapter = "Ethernet", network = (string?)"Office LAN", kind = "ethernet", ip = "192.168.1.23" } }.ToList()
                : NetworkInfo.Adapters().Where(a => a.Kind is "wifi" or "ethernet" or "vpn" && a.Ipv4.Count > 0)
                    .Select(a => new { adapter = a.Name, network = a.Network, kind = a.Kind, ip = a.Ipv4[0] }).ToList();
            return new
            {
                id = _data.Id, name = Machine, port = Port, listening = Listening, error = Error, firewall = Firewall,
                demo = _engine.Demo, allowChanges = _data.AllowChanges, version = WebServer.AppVersion,
                pairing = _code == null ? null : new { code = _code, until = NetUtil.UnixMs(_codeUntil) },
                mains = _data.Mains.OrderBy(x => x.Name).Select(x => new { id = x.Id, name = x.Name, pairedAt = x.PairedAt, lastSeen = x.LastSeen, address = x.LastAddress }),
                addresses = ips,
                mode = _engine.Mode, elevated = _engine.Elevated, paused = _engine.Paused,
                geo = new { edition = _engine.Geo.HasCity ? _engine.Geo.Edition : null, city = _engine.Geo.HasCity },
            };
        }
    }

    /// <summary>The network side for a saved log, without names or addresses.</summary>
    public IEnumerable<LogFact> LogFacts()
    {
        lock (_gate)
            return new LogFact[]
            {
                new("Paired with", _data.Mains.Count switch { 0 => "no PC", 1 => "1 PC", var n => $"{n} PCs" }),
                new("Listening", Listening ? $"yes, port {Port}" : $"no: {Error}"),
                new("Firewall rule", Firewall ?? "unknown"),
                new("Paired PCs can make changes", _data.AllowChanges ? "yes" : "no"),
            };
    }

    public void SetAllowChanges(bool on)
    {
        lock (_gate) { _data.AllowChanges = on; Save(); }
        Log.Info($"Companion: changes from paired PCs {(on ? "allowed" : "not allowed")}");
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var n = _data.Mains.RemoveAll(m => m.Id == id);
            if (n > 0) Save();
            return n > 0;
        }
    }

    private void Save()
    {
        _lastSave = DateTime.UtcNow;
        try { RemoteConst.SaveJson(CompanionData.FilePath, _data); } catch (Exception ex) { Log.Error("Saving companion.json failed", ex); }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        lock (_gate) if (_data.Mains.Count > 0) Save();
        try { if (_app != null) await _app.DisposeAsync(); } catch { }
        _local?.Dispose();
        _cert?.Dispose();
    }
}
