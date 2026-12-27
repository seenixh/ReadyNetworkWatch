using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using ReadyNetworkWatch.Core;
using ReadyNetworkWatch.Remote;

namespace ReadyNetworkWatch.Web;

public interface IUiBridge
{
    void ShowDashboard(string? route);
    void SetWidgetVisible(bool? visible);
    void ApplyWidgetSettings();
    void RestartElevated();
    void OpenPath(string path);
    void OpenUrl(string url);
    void ExitApp();
}

/// <summary>Local-only HTTP server for the dashboard and widget (127.0.0.1, token-protected).</summary>
public sealed class WebServer : IAsyncDisposable
{
    // From <Version> in the .csproj (the installer reads the same value), without any "+build" suffix.
    public static readonly string AppVersion =
        (typeof(WebServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    private readonly TrafficEngine _engine;
    private readonly ReportBuilder _reports;
    private readonly SpeedTester _speed;
    private readonly UiChannel _ui;
    private WebApplication? _app;
    public int Port { get; private set; }
    /// <summary>Main app: the paired PCs whose data the dashboard can show instead of this PC's.</summary>
    public DeviceManager? Devices { get; set; }
    /// <summary>Companion: what the companion window shows and changes (pairing, who can see this PC).</summary>
    public CompanionServer? Companion { get; set; }
    /// <summary>New versions from GitHub Releases (Settings › Updates, the companion window).</summary>
    public UpdateService? Updates { get; set; }
    public string Token => _engine.Settings.Token;
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string Url(string page = "index.html", string hash = "") => $"{BaseUrl}/{page}?t={Token}{hash}";

    public WebServer(TrafficEngine engine, UiChannel ui)
    {
        _engine = engine;
        _ui = ui;
        _reports = new ReportBuilder(engine.Store, engine.Settings, () => engine.Exclusions);
        _speed = new SpeedTester(engine);
    }

    public async Task StartAsync()
    {
        foreach (var port in new[] { _engine.Settings.Port, 0 })
        {
            try
            {
                _app = Build(port);
                await _app.StartAsync();
                var addr = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
                Port = new Uri(addr).Port;
                Log.Info($"Web UI on {BaseUrl}");
                return;
            }
            catch (IOException ex)
            {
                Log.Warn($"Port {port} unavailable: {ex.Message}");
                if (_app != null) await _app.DisposeAsync();
            }
        }
        throw new InvalidOperationException("Could not start the local web server");
    }

    private WebApplication Build(int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = AppPaths.WebRoot,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port));
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.NumberHandling =
            System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals);
        var app = builder.Build();

        // A request that fails says so in the log (the path only: what was asked about can be personal).
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (Exception ex) when (!ctx.RequestAborted.IsCancellationRequested && ex is not BadHttpRequestException)
            {
                Log.Error($"{ctx.Request.Method} {ctx.Request.Path} failed", ex);
                if (!ctx.Response.HasStarted) ctx.Response.StatusCode = 500;
            }
        });
        app.Use(async (ctx, next) =>
        {
            var host = ctx.Request.Host.Host;
            if (host != "127.0.0.1" && host != "localhost") { ctx.Response.StatusCode = 400; return; }
            var t = ctx.Request.Query["t"].ToString();
            if (t.Length > 0 && t == Token)
                ctx.Response.Cookies.Append("ta", Token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true });
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                bool ok = ctx.Request.Cookies["ta"] == Token || ctx.Request.Headers["X-TA-Token"] == Token || t == Token;
                if (!ok) { ctx.Response.StatusCode = 401; return; }
                ctx.Response.Headers.CacheControl = "no-store";
                // Another PC is selected in the dashboard: the same request is answered by that PC's companion.
                if (Devices != null && RemoteDevice(ctx) is { } dev)
                {
                    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                    await Devices.ForwardAsync(ctx, dev);
                    return;
                }
            }
            else ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(AppPaths.WebRoot) });
        MapApi(app);
        return app;
    }

    /// <summary>The paired PC a dashboard request is meant for (header X-RNW-Device or ?pc=), or null for this PC.</summary>
    private string? RemoteDevice(HttpContext ctx)
    {
        var path = ctx.Request.Path;
        // Pairing, the window process, updates and this PC's own windows always mean this PC.
        if (path.StartsWithSegments("/api/devices") || path.StartsWithSegments("/api/ui") || path.StartsWithSegments("/api/companion")
            || path.StartsWithSegments("/api/update") || path.StartsWithSegments("/api/logs")) return null;
        var id = ctx.Request.Headers["X-RNW-Device"].ToString();
        if (id.Length == 0) id = ctx.Request.Query["pc"].ToString();
        return id.Length == 0 || id == "self" || id == Devices?.SelfId ? null : id;
    }

    private static long Q(HttpRequest r, string k, long def) => long.TryParse(r.Query[k], out var v) ? v : def;

    private void MapApi(WebApplication app)
    {
        var e = _engine;
        var s = e.Settings;

        app.MapGet("/api/meta", () => Results.Json(new
        {
            version = AppVersion, mode = e.Mode, modeDetail = e.ModeDetail, elevated = e.Elevated, demo = e.Demo,
            geo = new { status = e.Geo.Status, detail = e.Geo.StatusDetail, progress = e.Geo.Progress, city = e.Geo.HasCity, asn = e.Geo.HasAsn, date = e.Geo.CityDate,
                        edition = e.Geo.Edition, upToDate = e.Geo.UpToDate, result = e.Geo.LastResult },
            home = HomeInfo(), port = Port, startup = Startup.State(), dbBytes = e.Store.SizeBytes(e.DbPath), dbPath = e.DbPath,
            dataDir = AppPaths.DataDir,
        }));

        app.MapGet("/api/live", (HttpRequest r) => Results.Json(e.Live(Q(r, "v", 0), Q(r, "st", 0), Q(r, "a", 0))));

        app.MapGet("/api/flows", (HttpRequest r) =>
            Results.Json(e.Flows(r.Query["scope"].ToString() is { Length: > 0 } sc ? sc : "all", r.Query["app"], r.Query["ip"], (int)Q(r, "limit", 1500))));

        app.MapGet("/api/host", (HttpRequest r) => e.HostDetail(r.Query["ip"].ToString()) is { } d ? Results.Json(d) : Results.NotFound());

        app.MapGet("/api/report", (HttpRequest r) =>
        {
            long to = Q(r, "to", NetUtil.NowMs()), from = Q(r, "from", to - 86_400_000);
            var app = r.Query["app"].ToString();
            e.Flush();
            return Results.Json(_reports.Build(from, to, app.Length > 0 ? app : null));
        });

        app.MapGet("/api/app", (HttpRequest r) =>
        {
            var key = r.Query["key"].ToString();
            long to = Q(r, "to", NetUtil.NowMs()), from = Q(r, "from", to - 7 * 86_400_000L);
            e.Flush();
            return Results.Json(new { live = e.AppLive(key), report = _reports.Build(from, to, key) });
        });

        app.MapGet("/api/alerts", (HttpRequest r) =>
            Results.Json(e.Store.GetAlerts(Q(r, "from", 0), Q(r, "to", long.MaxValue), (int)Q(r, "limit", 500))));

        app.MapGet("/api/export.csv", (HttpRequest r) =>
        {
            long to = Q(r, "to", NetUtil.NowMs()), from = Q(r, "from", to - 86_400_000);
            e.Flush();
            var csv = _reports.Csv(from, to);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(csv), "text/csv",
                $"ready-network-watch-{DateTime.Now:yyyyMMdd-HHmm}.csv");
        });

        app.MapGet("/api/icon", (HttpRequest r) =>
        {
            var key = r.Query["app"].ToString();
            var path = e.AppPath(key);
            var png = e.Procs.GetIconPng(path);
            r.HttpContext.Response.Headers.CacheControl = "private, max-age=3600";
            // 204 rather than 404: the page falls back to a letter badge without logging an error.
            return png != null ? Results.File(png, "image/png") : Results.NoContent();
        });

        app.MapGet("/api/dns", () => Results.Json(e.Names.Queries.OrderByDescending(q => q.Count).Take(200)
            .Select(q => new { name = q.Name, count = q.Count, last = q.Last })));

        app.MapGet("/api/settings", () => Results.Json(s, AppSettings.JsonOpts));

        app.MapPost("/api/settings", async (HttpRequest r) =>
        {
            var patch = await JsonNode.ParseAsync(r.Body) as JsonObject;
            if (patch == null) return Results.BadRequest();
            patch.Remove("token"); patch.Remove("port"); patch.Remove("firewallRules"); patch.Remove("exclusions");
            patch.Remove("watch"); patch.Remove("speedTestConsent");   // these have their own actions
            var current = JsonSerializer.SerializeToNode(s, AppSettings.JsonOpts) as JsonObject ?? new JsonObject();
            Merge(current, patch);
            var updated = current.Deserialize<AppSettings>(AppSettings.JsonOpts);
            if (updated == null) return Results.BadRequest();
            var threatsBefore = JsonSerializer.Serialize(s.Threats, AppSettings.JsonOpts);
            var checkedBefore = s.CheckForUpdates;
            CopySettings(updated, s);
            s.Normalize();
            s.Save();                                   // also tells the window process to apply it
            e.Names.ReverseEnabled = s.ReverseDns && !e.Demo;
            if (JsonSerializer.Serialize(s.Threats, AppSettings.JsonOpts) != threatsBefore)
                _ = Task.Run(async () => { await e.Threats.RefreshAsync(force: false); e.RecheckThreats(); });
            ThreadPool.QueueUserWorkItem(_ => e.UpdateUsage());
            if (s.CheckForUpdates && !checkedBefore) Updates?.Nudge();
            return Results.Json(s, AppSettings.JsonOpts);
        });

        // The window process (tray, dashboard, widget) long-polls this for commands and the tray's numbers.
        app.MapGet("/api/ui/poll", async (HttpRequest r, CancellationToken ct) =>
        {
            var (seq, cmds) = await _ui.Wait(Q(r, "since", -1), (int)Math.Clamp(Q(r, "wait", 0), 0, 5000), ct);
            var (up, down) = e.Rates();
            return Results.Json(new
            {
                seq, cmds,
                status = new
                {
                    up, down, paused = e.Paused, mode = e.Mode, demo = e.Demo, elevated = e.Elevated, pid = Environment.ProcessId,
                    top = e.TopAppsNow(2).Select(t => new { name = t.app, rate = t.rate }),
                    role = Companion != null ? "companion" : "main",
                    shared = Companion?.SharedWith, pairing = Companion?.PairingCode,
                    // After an update: open the window on the Updates card (once).
                    updateCard = Updates?.ShowCard == true,
                },
            });
        });

        // ---------------------------------------------------------------- threat lists, search, networks, speed tests

        app.MapGet("/api/threats", () => Results.Json(e.Threats.Status()));

        app.MapPost("/api/threats/update", () =>
        {
            _ = Task.Run(async () => { await e.Threats.RefreshAsync(force: true); e.RecheckThreats(); });
            return Results.Json(new { started = true });
        });

        app.MapGet("/api/search", (HttpRequest r) =>
        {
            var q = r.Query["q"].ToString();
            long to = Q(r, "to", NetUtil.NowMs()), from = Q(r, "from", 0);
            if (q.Trim().Length < 2)
                return Results.Json(new { q, from, to, servers = Array.Empty<object>(), orgs = Array.Empty<object>(), countries = Array.Empty<object>(), apps = Array.Empty<object>() });
            e.Flush();
            return Results.Json(_reports.Search(q, from, to, e.Threats.Enabled ? e.Threats.Match : null));
        });

        app.MapGet("/api/network", () =>
        {
            e.Flush();
            long nowH = NetUtil.NowMs() / 3_600_000;
            long today = new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds() / 3_600_000;
            static bool Shown(string net) => !net.StartsWith("loopback|", StringComparison.Ordinal);
            object Totals(long from) => e.Store.NetworkTotals(from, nowH).Where(x => Shown(x.net))
                .Select(x => ReportBuilder.NetworkRow(x.net, x.sent, x.recv)).ToList();
            var daily = e.Store.NetworkByHour(today - 29 * 24, nowH).Where(x => Shown(x.net))
                .GroupBy(x => (day: new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(x.hour * 3600).LocalDateTime.Date).ToUnixTimeMilliseconds(), x.net))
                .Select(g => new { d = g.Key.day, net = g.Key.net, b = g.Sum(x => x.bytes) }).OrderBy(x => x.d).ToList();
            return Results.Json(new { today = Totals(today), week = Totals(today - 6 * 24), month = Totals(today - 29 * 24), daily });
        });

        app.MapGet("/api/speedtest", () => Results.Json(_speed.State()));

        // ---------------------------------------------------------------- updates (this PC's copy, from GitHub Releases)

        app.MapGet("/api/update", () => Updates == null ? Results.NotFound() : Results.Json(Updates.State()));

        app.MapPost("/api/update", async (HttpRequest r) =>
        {
            if (Updates == null) return Results.NotFound();
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            switch (body?["action"]?.ToString())
            {
                case "check":
                    await Updates.CheckAsync(manual: true);
                    return Results.Json(new { ok = true, state = Updates.State() });
                // Download and install; Cancel while it downloads.
                case "install":
                {
                    var (ok, message) = Updates.InstallOrCancel();
                    return Results.Json(new { ok, message, state = Updates.State() });
                }
                case "skip":
                    Updates.ToggleSkip();
                    return Results.Json(new { ok = true, state = Updates.State() });
                // The window process reports on Setup: started (with its process ID), closing, declined or failed.
                case "setupResult":
                    Updates.SetupResult(body["result"]?.ToString() ?? "", body["detail"]?.ToString(),
                        int.TryParse(body["pid"]?.ToString(), out var pid) ? pid : 0);
                    return Results.Json(new { ok = true });
                // The window opened on the Updates card after an update.
                case "shown":
                    Updates.CardShown();
                    return Results.Json(new { ok = true });
                default: return Results.BadRequest(new { ok = false, message = "Unknown action" });
            }
        });

        // ---------------------------------------------------------------- logs (this PC's; a companion's are saved there)

        // The window process saves the file (Save logs…); a dashboard open in a browser downloads it.
        app.MapGet("/api/logs/facts", () => Results.Json(LogFacts()));
        app.MapGet("/api/logs", () => Results.File(System.Text.Encoding.UTF8.GetBytes(LogReport.Build(LogFacts(), Log.Files)), "text/plain; charset=utf-8", LogReport.FileName));

        // Errors in the pages themselves (dashboard, widget, companion window).
        app.MapPost("/api/logs/page-error", async (HttpRequest r) =>
        {
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            static string Cut(string? s, int max) => s == null ? "" : s.Length > max ? s[..max] + "…" : s;
            Log.Error($"Page error in {Cut(body?["page"]?.ToString(), 60)}: {Cut(body?["error"]?.ToString(), 3000)}");
            return Results.Json(new { ok = true });
        });

        // ---------------------------------------------------------------- paired PCs (main app)

        app.MapGet("/api/devices", () => Devices == null
            ? Results.Json(new { role = "companion", self = new { id = Companion?.Id, name = AppRole.MachineName }, devices = Array.Empty<object>() })
            : Results.Json(Devices.List()));

        app.MapGet("/api/devices/discover", async () =>
        {
            if (Devices == null) return Results.Json(new { found = Array.Empty<object>() });
            var found = await Devices.DiscoverAsync(TimeSpan.FromSeconds(1.5));
            return Results.Json(new { found });
        });

        app.MapPost("/api/devices/pair", async (HttpRequest r) =>
        {
            if (Devices == null) return Results.Json(new { ok = false, message = "This copy of Ready Network Watch is a companion; pair from the main app." });
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            var (ok, message, id) = await Devices.PairAsync(body?["address"]?.ToString() ?? "", body?["code"]?.ToString() ?? "");
            return Results.Json(new { ok, message, id });
        });

        app.MapPost("/api/devices/rename", async (HttpRequest r) =>
        {
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            bool ok = Devices?.Rename(body?["id"]?.ToString() ?? "", body?["name"]?.ToString() ?? "") == true;
            return Results.Json(new { ok, message = ok ? "Renamed." : "Enter a name." });
        });

        app.MapPost("/api/devices/remove", async (HttpRequest r) =>
        {
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            bool ok = Devices != null && await Devices.RemoveAsync(body?["id"]?.ToString() ?? "");
            return Results.Json(new { ok });
        });

        // ---------------------------------------------------------------- the companion's own window

        app.MapGet("/api/companion", () => Companion == null ? Results.Json(new { role = "main" }) : Results.Json(Companion.LocalStatus()));

        app.MapPost("/api/companion", async (HttpRequest r) =>
        {
            if (Companion == null) return Results.Json(new { ok = false });
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            switch (body?["action"]?.ToString())
            {
                case "pair": Companion.StartPairing(); break;
                case "stopPairing": Companion.StopPairing(); break;
                case "allowChanges": Companion.SetAllowChanges(body["on"]?.ToString() == "true"); break;
                case "remove": Companion.Remove(body["id"]?.ToString() ?? ""); break;
                default: return Results.Json(new { ok = false, message = "Unknown action" });
            }
            return Results.Json(new { ok = true, status = Companion.LocalStatus() });
        });

        app.MapPost("/api/speedtest/start", async (HttpRequest r) =>
        {
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            string? A(string k) => body?[k]?.ToString();
            string? peer = A("peer"), code = A("code");
            // A paired PC: no address or code to type, it is asked to get ready over the paired connection.
            if (A("device") is { Length: > 0 } dev && Devices != null)
            {
                var prep = await Devices.PrepareSpeedTestAsync(dev);
                if (!prep.ok) return Results.Json(new { ok = false, message = prep.message });
                (peer, code) = (prep.host, prep.code);
            }
            var (ok, message) = _speed.Start(A("kind") ?? "", A("adapter"), peer, code);
            return Results.Json(new { ok, message });
        });

        app.MapPost("/api/speedtest/cancel", () => { _speed.Cancel(); return Results.Json(new { ok = true }); });

        app.MapPost("/api/speedtest/receiver", async (HttpRequest r) =>
        {
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            if (body?["on"]?.ToString() == "true")
            {
                var (ok, message) = _speed.StartReceiver();
                return Results.Json(new { ok, message });
            }
            _speed.StopReceiver();
            return Results.Json(new { ok = true, message = "Stopped waiting for a test from another PC." });
        });

        app.MapPost("/api/geo/download", () =>
        {
            _ = Task.Run(() => e.Geo.DownloadAsync());
            return Results.Json(new { started = true });
        });

        app.MapPost("/api/action", async (HttpRequest r) =>
        {
            var body = await JsonNode.ParseAsync(r.Body) as JsonObject;
            var action = body?["action"]?.GetValue<string>() ?? "";
            string? Arg(string k) => body?[k]?.ToString();
            switch (action)
            {
                case "showDashboard": _ui.ShowDashboard(Arg("route")); break;
                case "widget": _ui.SetWidgetVisible(Arg("visible") is { } v ? v == "true" : null); break;
                case "restartAdmin": _ui.RestartElevated(); break;
                case "exit": _ui.ExitApp(); break;
                case "pause": e.Paused = true; break;
                case "resume": e.Paused = false; break;
                case "resetSession": e.ResetSession(); break;
                case "clearHistory": e.Store.ClearAll(); e.ClearAlerts(); break;
                case "openPath":
                    if (Arg("app") is { } ak && e.AppPath(ak) is { } p) _ui.OpenPath(p);
                    else if (Arg("path") == "data") _ui.OpenPath(AppPaths.DataDir);
                    break;
                case "openUrl":
                    var url = Arg("url") ?? "";
                    if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) _ui.OpenUrl(url);
                    break;
                case "setHome":
                    if (double.TryParse(Arg("lat"), System.Globalization.CultureInfo.InvariantCulture, out var lat) &&
                        double.TryParse(Arg("lon"), System.Globalization.CultureInfo.InvariantCulture, out var lon))
                    {
                        s.HomeLat = Math.Clamp(lat, -85, 85); s.HomeLon = Math.Clamp(lon, -180, 180); s.HomeLabel = Arg("label") ?? "Custom location";
                        s.Save();
                    }
                    break;
                case "detectHome":
                    return Results.Json(await DetectHomeAsync());
                case "blockApp":
                {
                    if (!e.Elevated) return Results.Json(new { ok = false, message = "Blocking needs administrator rights. Restart as administrator first." });
                    var key = Arg("app") ?? "";
                    var path = e.AppPath(key);
                    if (path == null) return Results.Json(new { ok = false, message = "This app's file location is unknown, so it can't be blocked by program." });
                    var (ok, msg, rule) = Firewall.BlockApp(key, path);
                    if (rule != null) { s.FirewallRules.Add(rule); s.Save(); }
                    return Results.Json(new { ok, message = msg });
                }
                case "blockIp":
                {
                    if (!e.Elevated) return Results.Json(new { ok = false, message = "Blocking needs administrator rights. Restart as administrator first." });
                    var (ok, msg, rule) = Firewall.BlockIp(Arg("ip") ?? "");
                    if (rule != null) { s.FirewallRules.Add(rule); s.Save(); }
                    return Results.Json(new { ok, message = msg });
                }
                case "unblock":
                {
                    if (!e.Elevated) return Results.Json(new { ok = false, message = "Removing rules needs administrator rights." });
                    var name = Arg("name") ?? "";
                    var (ok, msg) = Firewall.Remove(name);
                    s.FirewallRules.RemoveAll(x => x.Name == name);
                    s.Save();
                    return Results.Json(new { ok, message = msg });
                }
                case "exclude":
                {
                    // Stop counting, mapping and recording a server, host name or app; reports leave it out too.
                    var (rule, error) = ExclusionRule.Create(Arg("kind"), Arg("value"), Arg("label"));
                    if (rule == null) return Results.Json(new { ok = false, message = error });
                    bool added;
                    lock (s.Exclusions)
                    {
                        added = !s.Exclusions.Any(x => x.SameAs(rule.Kind, rule.Value));
                        if (added) { s.Exclusions.Add(rule); s.Save(); }
                        e.SetExclusions(s.Exclusions.ToList());
                    }
                    var what = rule.Kind switch { "ip" => rule.Value, "host" => rule.Value + " (and its subdomains)", _ => rule.Label ?? rule.Value };
                    return Results.Json(new { ok = true, message = added ? $"Excluded {what}." : $"{what} is already excluded." });
                }
                case "unexclude":
                {
                    string kind = Arg("kind") ?? "", value = Arg("value") ?? "";
                    lock (s.Exclusions)
                    {
                        if (s.Exclusions.RemoveAll(x => x.SameAs(kind, value)) > 0) s.Save();
                        e.SetExclusions(s.Exclusions.ToList());
                    }
                    return Results.Json(new { ok = true, message = $"{value} is no longer excluded." });
                }
                case "watch":
                {
                    // Raise an alert when an app connects to a company's or a country's servers.
                    var (rule, error) = ExclusionRule.Create(Arg("kind"), Arg("value"), Arg("label"));
                    if (rule == null || rule.Kind is not ("org" or "country"))
                        return Results.Json(new { ok = false, message = rule == null ? error : "Choose a company or a country to watch." });
                    bool added;
                    List<ExclusionRule> list;
                    lock (s.Exclusions)
                    {
                        added = !s.Watch.Any(x => x.SameAs(rule.Kind, rule.Value));
                        if (added) { s.Watch.Add(rule); s.Save(); }
                        list = s.Watch.ToList();
                    }
                    e.SetWatch(list);
                    var what = rule.Label ?? rule.Value;
                    return Results.Json(new { ok = true, message = added ? $"You'll get an alert when an app connects to {what}." : $"{what} is already on your watch list." });
                }
                case "unwatch":
                {
                    string kind = Arg("kind") ?? "", value = Arg("value") ?? "";
                    List<ExclusionRule> list;
                    lock (s.Exclusions)
                    {
                        if (s.Watch.RemoveAll(x => x.SameAs(kind, value)) > 0) s.Save();
                        list = s.Watch.ToList();
                    }
                    e.SetWatch(list);
                    return Results.Json(new { ok = true, message = $"Stopped watching {value}." });
                }
                case "speedConsent":
                    s.SpeedTestConsent = Arg("accept") == "true";
                    s.Save();
                    break;
                case "startup":
                {
                    if (Arg("enabled") == "true") { var (ok, msg) = Startup.Enable(e.Elevated); return Results.Json(new { ok, message = msg }); }
                    Startup.Disable();
                    return Results.Json(new { ok = true, message = "Removed from startup." });
                }
                default: return Results.BadRequest(new { ok = false, message = "Unknown action" });
            }
            return Results.Json(new { ok = true });
        });
    }

    /// <summary>
    /// The summary at the top of a saved log: how this copy runs and is set up. Only what helps with a problem, and
    /// never which servers, apps, networks or places there are: those are counted at most.
    /// </summary>
    public List<LogFact> LogFacts()
    {
        var e = _engine;
        var s = e.Settings;
        LogReport.LearnNames(s);
        var facts = new List<LogFact>();
        void Add(string name, Func<string> value)
        {
            try { facts.Add(new(name, value())); }
            catch (Exception ex) { facts.Add(new(name, "unknown: " + ex.Message)); }
        }
        static string OnOff(bool on) => on ? "on" : "off";
        Add("Capture", () => $"{e.Mode}{(e.Paused ? ", paused" : "")}. {e.ModeDetail}");
        Add("Administrator", () => e.Elevated ? "yes" : "no");
        Add("Running for", () => (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime) is var t && t.TotalDays >= 1
            ? $"{(int)t.TotalDays} d {t.Hours} h" : $"{t.Hours} h {t.Minutes} min");
        Add("Memory", () => $"{System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1_048_576} MB");
        Add("Starts with Windows", () => Startup.State() switch { "task" => "yes, as administrator", "run" => "yes, in limited mode", var x => x });
        Add("History", () => $"{e.Store.SizeBytes(e.DbPath) / 1_048_576.0:0.0} MB, minutes kept {s.MinuteRetentionDays} days, hours {s.HourRetentionDays} days");
        Add("Location database", () => $"{e.Geo.Status}{(e.Geo.Edition is { } ed ? $", {ed} edition" : "")}, city {(e.Geo.HasCity ? "yes" : "no")}, owner {(e.Geo.HasAsn ? "yes" : "no")}, automatic updates {OnOff(s.GeoAutoUpdate)}"
            + (e.Geo.Status == "error" ? $". {e.Geo.StatusDetail}" : ""));
        Add("This PC's location", () => s.HomeLat != null ? "set" : "estimated from the time zone");
        Add("Networks", () => NetworkInfo.Adapters() is { Count: > 0 } all ? string.Join(", ", all.Select(a => $"{a.Kind} ({a.LinkBps / 1_000_000} Mbps)")) : "none");
        Add("Threat lists", () => $"{OnOff(s.Threats.Enabled)}, Spamhaus {OnOff(s.Threats.Spamhaus)}, Feodo {OnOff(s.Threats.Feodo)}, {s.Threats.CustomUrls.Count} added");
        Add("Alerts", () => $"new apps {OnOff(s.AlertNewApps)}, new countries {OnOff(s.AlertNewCountries)}, inbound {OnOff(s.AlertInbound)}, unsigned {OnOff(s.AlertUnsigned)}, usage {OnOff(s.AlertUsage)}, upload over {s.UploadAlertMbPerMin} MB a minute, Windows notifications {OnOff(s.NotifyAlerts)}");
        Add("Lists", () => $"{s.Exclusions.Count} exclusions, {s.Watch.Count} watched, {s.FirewallRules.Count} firewall blocks");
        Add("Other settings", () => $"reverse DNS {OnOff(s.ReverseDns)}, loopback {(s.HideLoopback ? "hidden" : "shown")}, theme {s.Theme}, units {s.Units}, close to tray {OnOff(s.CloseToTray)}, start minimized {OnOff(s.StartMinimized)}");
        if (Companion == null) Add("Widget", () => $"{(s.Widget.Visible ? "shown" : "hidden")}, {s.Widget.Mode}, {s.Widget.W} × {s.Widget.H}");
        if (Updates != null) facts.Add(Updates.LogFact());
        if (Devices != null) facts.AddRange(Devices.LogFacts());
        if (Companion != null) facts.AddRange(Companion.LogFacts());
        return facts;
    }

    private object HomeInfo()
    {
        var s = _engine.Settings;
        if (s.HomeLat is { } lat && s.HomeLon is { } lon) return new { lat, lon, label = s.HomeLabel, guessed = false };
        var g = HomeGuess.Guess();
        return new { lat = g.lat, lon = g.lon, label = g.label, guessed = true };
    }

    private async Task<object> DetectHomeAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var ipText = (await http.GetStringAsync("https://api.ipify.org")).Trim();
            if (!IPAddress.TryParse(ipText, out var ip)) return new { ok = false, message = "Could not determine your public IP." };
            var geo = _engine.Geo.LookupCity(ip);
            if (geo?.Lat == null) return new { ok = false, message = "Your public IP was found, but it isn't in the geolocation database. Install the database first." };
            var s = _engine.Settings;
            s.HomeLat = geo.Lat; s.HomeLon = geo.Lon;
            s.HomeLabel = string.Join(", ", new[] { geo.City, geo.Country }.Where(x => !string.IsNullOrEmpty(x)));
            s.Save();
            return new { ok = true, message = $"Location set to {s.HomeLabel}." };
        }
        catch (Exception ex) { return new { ok = false, message = ex.Message }; }
    }

    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (k, v) in patch.ToList())
        {
            var key = target.ContainsKey(k) ? k : target.Select(x => x.Key).FirstOrDefault(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase)) ?? k;
            if (v is JsonObject po && target[key] is JsonObject to) Merge(to, po);
            else target[key] = v?.DeepClone();
        }
    }

    private static void CopySettings(AppSettings src, AppSettings dst)
    {
        foreach (var p in typeof(AppSettings).GetProperties())
        {
            if (!p.CanWrite || p.Name is nameof(AppSettings.Token) or nameof(AppSettings.Port) or nameof(AppSettings.FirewallRules)
                or nameof(AppSettings.Exclusions) or nameof(AppSettings.Watch) or nameof(AppSettings.SpeedTestConsent)) continue;
            p.SetValue(dst, p.GetValue(src));
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _speed.Dispose(); } catch { }
        if (_app != null) await _app.DisposeAsync();
    }
}
