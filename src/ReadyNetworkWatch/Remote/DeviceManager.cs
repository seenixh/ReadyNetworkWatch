using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using ReadyNetworkWatch.Core;
using ReadyNetworkWatch.Enrichment;
using ReadyNetworkWatch.Web;

namespace ReadyNetworkWatch.Remote;

/// <summary>
/// The main app's side of remote viewing: the companion PCs it is paired with. It checks on each one every 10 seconds
/// (online, new alerts, this month's internet use), passes their warnings on as Windows notifications, relays the
/// dashboard's requests to whichever PC is selected, finds companions on the network, pairs with them, and sends
/// them its location database so they never download one.
/// </summary>
public sealed class DeviceManager : IDisposable
{
    private sealed class Conn
    {
        public HttpClient Http = null!;
        public JsonObject? Status;
        public DateTime? LastOk;
        public string? Error;
        public bool Revoked;
        public int Failures;
        public DateTime LastDiscovery = DateTime.MinValue;
        public bool GeoSending;
        public DateTime GeoRetryAt = DateTime.MinValue;
    }

    public sealed record Found(string Id, string Name, string Address, int Port, string? Version, bool Pairing, bool Paired);

    private readonly TrafficEngine _engine;
    private readonly UiChannel _ui;
    private readonly object _gate = new();
    private readonly DeviceData _data;
    private readonly Dictionary<string, Conn> _conns = new();
    private readonly System.Threading.Timer _timer;
    private int _polling;
    private DateTime _lastSave = DateTime.MinValue;

    public string SelfId => _data.SelfId;
    public static string SelfName => AppRole.MachineName;

    public DeviceManager(TrafficEngine engine, UiChannel ui)
    {
        _engine = engine;
        _ui = ui;
        _data = RemoteConst.LoadJson<DeviceData>(DeviceData.FilePath);
        if (string.IsNullOrEmpty(_data.SelfId)) { _data.SelfId = Guid.NewGuid().ToString("N"); Save(); }
        foreach (var d in _data.Devices) _conns[d.Id] = new Conn { Http = MakeClient(d) };
        _timer = new System.Threading.Timer(_ => _ = PollAllAsync(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
    }

    public bool Any { get { lock (_gate) return _data.Devices.Count > 0; } }

    private static string HostPart(string host) =>
        IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{host}]" : host;

    private static HttpClient MakeClient(PairedDevice d)
    {
        var pinned = d.CertHash;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            // Only the certificate seen when pairing is accepted: nothing else on the network can stand in for the companion.
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null && RemoteConst.Sha256Hex(cert.GetRawCertData()) == pinned,
            },
        };
        var http = new HttpClient(handler) { BaseAddress = new Uri($"https://{HostPart(d.Host)}:{d.Port}"), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", d.Key);
        return http;
    }

    private (PairedDevice d, Conn c)? Get(string id)
    {
        lock (_gate)
        {
            var d = _data.Devices.FirstOrDefault(x => x.Id == id);
            return d != null && _conns.TryGetValue(id, out var c) ? (d, c) : null;
        }
    }

    // ------------------------------------------------------------------ health checks

    private long CycleStartMs() =>
        new DateTimeOffset(TrafficEngine.UsageCycle(DateTime.Now, _engine.Settings.UsageCycleDay).start).ToUnixTimeMilliseconds();

    private async Task PollAllAsync()
    {
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            List<(PairedDevice, Conn)> all;
            lock (_gate) all = _data.Devices.Select(d => (d, _conns[d.Id])).ToList();
            await Task.WhenAll(all.Select(x => PollOne(x.Item1, x.Item2)));
        }
        catch (Exception ex) { Log.Error("Checking paired PCs failed", ex); }
        finally { Interlocked.Exchange(ref _polling, 0); }
    }

    private async Task PollOne(PairedDevice d, Conn c)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var r = await c.Http.GetAsync($"/rnw/status?from={CycleStartMs()}", cts.Token);
            if (r.StatusCode == HttpStatusCode.Unauthorized)
            {
                lock (_gate) { c.Revoked = true; c.Error = $"{d.Name} no longer accepts this PC. Remove it and pair again."; c.LastOk = null; }
                return;
            }
            r.EnsureSuccessStatusCode();
            var st = JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token)) as JsonObject;
            lock (_gate)
            {
                bool wasOff = c.LastOk == null || c.Failures > 0;
                c.Status = st; c.LastOk = DateTime.UtcNow; c.Failures = 0; c.Error = null; c.Revoked = false;
                d.LastSeen = NetUtil.NowMs();
                if (st?["name"]?.ToString() is { Length: > 0 } mn && mn != d.MachineName) { d.MachineName = mn; Save(); }
                if (wasOff) Log.Info($"Paired PC {PrivacyMask.Pc(d.Name)} is online ({PrivacyMask.Pc(d.Host)})");
            }
            PassOnAlerts(d, st?["alerts"] as JsonArray);
            MaybeSendGeo(d, c, st?["geo"] as JsonObject);
            if (DateTime.UtcNow - _lastSave > TimeSpan.FromMinutes(5)) lock (_gate) Save();
        }
        catch (Exception ex)
        {
            bool rediscover;
            lock (_gate)
            {
                c.Failures++;
                c.Error = ex is TaskCanceledException ? "No answer" : ex.InnerException?.Message ?? ex.Message;
                rediscover = c.Failures >= 2 && DateTime.UtcNow - c.LastDiscovery > TimeSpan.FromMinutes(1);
                if (rediscover) c.LastDiscovery = DateTime.UtcNow;
            }
            if (c.Failures == 1) Log.Info($"Paired PC {PrivacyMask.Pc(d.Name)} isn't answering at {PrivacyMask.Pc(d.Host)}: {c.Error}");
            // Its address may have changed (the router handed out a new one): look for it by its id.
            if (rediscover) _ = Rediscover(d);
        }
    }

    /// <summary>Shows a companion's new warnings as Windows notifications (its older alerts are not repeated).</summary>
    private void PassOnAlerts(PairedDevice d, JsonArray? alerts)
    {
        if (alerts == null) return;
        var list = alerts.OfType<JsonObject>().Select(a => (id: (long?)a["id"] ?? 0, sev: a["severity"]?.ToString() ?? "info",
            title: a["title"]?.ToString() ?? "", detail: a["detail"]?.ToString() ?? "")).ToList();
        long max = list.Count > 0 ? list.Max(a => a.id) : 0;
        List<(long id, string sev, string title, string detail)> fresh;
        lock (_gate)
        {
            // First contact, or the companion's history was cleared: start from here without a burst of old alerts.
            if (d.LastAlertId < 0 || max < d.LastAlertId) { d.LastAlertId = max; Save(); return; }
            fresh = list.Where(a => a.id > d.LastAlertId && a.sev != "info").OrderBy(a => a.id).ToList();
            if (max > d.LastAlertId) { d.LastAlertId = max; Save(); }
        }
        if (!_engine.Settings.NotifyAlerts) return;
        foreach (var a in fresh.TakeLast(3))
            _ui.Post("alert", new JsonObject
            {
                ["title"] = $"{d.Name}: {a.title}", ["detail"] = a.detail, ["severity"] = a.sev, ["route"] = $"#/alerts?pc={d.Id}",
            });
    }

    /// <summary>Sends this PC's location database to a companion that has none or an older edition.</summary>
    private void MaybeSendGeo(PairedDevice d, Conn c, JsonObject? geo)
    {
        if (_engine.Demo || !_engine.Geo.HasCity || !_engine.Geo.HasAsn || _engine.Geo.Edition is not { } mine) return;
        var theirs = geo?["edition"]?.ToString();
        bool theirAsn = geo?["asn"]?.GetValue<bool>() == true;
        if (theirAsn && theirs != null && string.CompareOrdinal(theirs, mine) >= 0) return;
        lock (_gate)
        {
            if (c.GeoSending || DateTime.UtcNow < c.GeoRetryAt) return;
            c.GeoSending = true;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                Log.Info($"Sending the location database ({mine}) to {PrivacyMask.Pc(d.Name)}");
                foreach (var which in new[] { "asn", "city" })
                {
                    await using var fs = new FileStream(GeoIpService.FileFor(which), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var content = new StreamContent(fs, 1 << 16);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
                    using var r = await c.Http.PutAsync($"/rnw/geo/{which}?edition={mine}", content, cts.Token);
                    r.EnsureSuccessStatusCode();
                }
                Log.Info($"Sent the location database to {PrivacyMask.Pc(d.Name)}");
            }
            catch (Exception ex)
            {
                Log.Warn($"Sending the location database to {PrivacyMask.Pc(d.Name)} failed: {ex.Message}");
                lock (_gate) c.GeoRetryAt = DateTime.UtcNow.AddHours(1);
            }
            finally { lock (_gate) c.GeoSending = false; }
        });
    }

    private async Task Rediscover(PairedDevice d)
    {
        try
        {
            var hit = (await DiscoverAsync(TimeSpan.FromSeconds(1.5))).FirstOrDefault(f => f.Id == d.Id);
            if (hit == null || (hit.Address == d.Host && hit.Port == d.Port)) return;
            lock (_gate)
            {
                Log.Info($"Paired PC {PrivacyMask.Pc(d.Name)} moved from {PrivacyMask.Pc(d.Host)} to {PrivacyMask.Pc(hit.Address)}");
                d.Host = hit.Address; d.Port = hit.Port;
                var old = _conns[d.Id].Http;
                _conns[d.Id].Http = MakeClient(d);
                old.Dispose();
                Save();
            }
            await PollOne(d, _conns[d.Id]);
        }
        catch (Exception ex) { Log.Warn("Looking for a paired PC failed: " + ex.Message); }
    }

    // ------------------------------------------------------------------ for the dashboard

    private bool Online(Conn c) => c.LastOk is { } t && DateTime.UtcNow - t < TimeSpan.FromSeconds(35) && !c.Revoked;

    public object List()
    {
        lock (_gate)
        {
            return new
            {
                self = new
                {
                    id = SelfId, name = SelfName,
                    // For the sidebar's alert count on this PC while another PC is shown.
                    alerts = SelfAlerts(),
                },
                devices = _data.Devices.Select(d =>
                {
                    var c = _conns[d.Id];
                    var s = c.Status;
                    return new
                    {
                        id = d.Id, name = d.Name, machine = d.MachineName, host = d.Host, port = d.Port, pairedAt = d.PairedAt,
                        lastSeen = d.LastSeen, online = Online(c), error = c.Error, revoked = c.Revoked,
                        version = s?["version"]?.ToString(), readOnly = s?["allowChanges"]?.GetValue<bool>() != true,
                        paused = s?["paused"]?.GetValue<bool>() == true, mode = s?["mode"]?.ToString(), demo = s?["demo"]?.GetValue<bool>() == true,
                        usage = (long?)s?["usage"]?["used"], geo = s?["geo"]?["edition"]?.ToString(), geoSending = c.GeoSending,
                        alerts = (s?["alerts"] as JsonArray)?.OfType<JsonObject>().Select(a => new { id = (long?)a["id"], severity = a["severity"]?.ToString() }).ToList(),
                    };
                }).ToList(),
            };
        }
    }

    /// <summary>The paired PCs for a saved log: their versions and state, without their names.</summary>
    public IEnumerable<LogFact> LogFacts()
    {
        lock (_gate)
        {
            var facts = new List<LogFact> { new("Monitored PCs", _data.Devices.Count == 0 ? "none" : $"{_data.Devices.Count}") };
            foreach (var d in _data.Devices)
            {
                var c = _conns[d.Id];
                facts.Add(new("  " + PrivacyMask.Pc(d.Name), c.Revoked ? "no longer accepts this PC"
                    : $"{(Online(c) ? "online" : "offline")}, companion {c.Status?["version"]?.ToString() ?? "(version unknown)"}, capture {c.Status?["mode"]?.ToString() ?? "unknown"}"
                      + (c.Error != null ? $", {c.Error}" : "")));
            }
            return facts;
        }
    }

    private object SelfAlerts()
    {
        try { return _engine.Store.GetAlerts(0, long.MaxValue, 40).Select(a => new { id = a.Id, severity = a.Severity }).ToList(); }
        catch { return Array.Empty<object>(); }
    }

    /// <summary>Each paired PC's internet use this billing month, as last reported, for the "all PCs" total.</summary>
    public List<(string name, long used, bool online)> Usage()
    {
        lock (_gate)
            return _data.Devices.Select(d => (d.Name, (long?)_conns[d.Id].Status?["usage"]?["used"] ?? 0L, Online(_conns[d.Id]))).ToList();
    }

    public bool Rename(string id, string name)
    {
        name = new string((name ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (name.Length == 0) return false;
        if (name.Length > 40) name = name[..40];
        lock (_gate)
        {
            var d = _data.Devices.FirstOrDefault(x => x.Id == id);
            if (d == null) return false;
            d.Name = name;
            Save();
            return true;
        }
    }

    /// <summary>Forgets a PC here and asks it to forget this one (if it can be reached).</summary>
    public async Task<bool> RemoveAsync(string id)
    {
        if (Get(id) is not { } got) return false;
        var (d, c) = got;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var _ = await c.Http.PostAsync("/rnw/unpair", null, cts.Token);
        }
        catch { /* offline: it keeps a key nobody has any more */ }
        lock (_gate)
        {
            _data.Devices.Remove(d);
            _conns.Remove(id);
            Save();
        }
        c.Http.Dispose();
        Log.Info($"Removed paired PC {PrivacyMask.Pc(d.Name)}");
        return true;
    }

    // ------------------------------------------------------------------ finding and pairing

    /// <summary>Asks the local network who is running Ready Network Watch Companion.</summary>
    public async Task<List<Found>> DiscoverAsync(TimeSpan wait)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        var probe = Encoding.ASCII.GetBytes(RemoteConst.DiscoverProbe);
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast, IPAddress.Loopback };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.PrefixLength is < 8 or > 30) continue;
                    uint ip = BitConverter.ToUInt32(ua.Address.GetAddressBytes().Reverse().ToArray(), 0);
                    uint mask = uint.MaxValue << (32 - ua.PrefixLength);
                    targets.Add(new IPAddress(BitConverter.GetBytes(ip | ~mask).Reverse().ToArray()));   // e.g. 192.168.1.255
                }
            }
        }
        catch { }
        foreach (var t in targets)
            try { await udp.SendAsync(probe, new IPEndPoint(t, RemoteConst.DiscoveryPort)); } catch { }

        var found = new Dictionary<string, Found>();
        var until = DateTime.UtcNow + wait;
        HashSet<string> paired;
        lock (_gate) paired = _data.Devices.Select(x => x.Id).ToHashSet();
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var cts = new CancellationTokenSource(until - DateTime.UtcNow);
                var r = await udp.ReceiveAsync(cts.Token);
                if (!RemoteConst.IsLocalNetwork(r.RemoteEndPoint.Address)) continue;
                using var doc = JsonDocument.Parse(r.Buffer);
                var o = doc.RootElement;
                if (!o.TryGetProperty("rnw", out _) || o.GetProperty("id").GetString() is not { Length: > 0 } id) continue;
                var addr = NetUtil.Normalize(r.RemoteEndPoint.Address).ToString();
                // The same PC can answer on several addresses: prefer a real network address to 127.0.0.1.
                if (found.TryGetValue(id, out var prev) && !IPAddress.IsLoopback(IPAddress.Parse(prev.Address))) continue;
                found[id] = new Found(id, o.GetProperty("name").GetString() ?? "PC", addr,
                    o.TryGetProperty("port", out var p) && p.GetInt32() > 0 ? p.GetInt32() : RemoteConst.Port,
                    o.TryGetProperty("version", out var v) ? v.GetString() : null,
                    o.TryGetProperty("pairing", out var pg) && pg.GetBoolean(), paired.Contains(id));
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
        return found.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Pairs with a companion using the 6-digit code it shows. Its certificate is pinned from here on.</summary>
    public async Task<(bool ok, string message, string? id)> PairAsync(string address, string code)
    {
        address = (address ?? "").Trim();
        code = new string((code ?? "").Where(char.IsAsciiDigit).ToArray());
        if (address.Length == 0) return (false, "Choose a PC, or enter its name or IP address.", null);
        if (code.Length != 6) return (false, "Enter the 6-digit code shown on the other PC.", null);
        int port = RemoteConst.Port;
        // "192.168.1.20:47820" or "[fe80::1]:47820"
        if (address.StartsWith('[') && address.IndexOf(']') is var rb and > 0)
        {
            if (address.Length > rb + 2 && address[rb + 1] == ':' && int.TryParse(address[(rb + 2)..], out var p6)) port = p6;
            address = address[1..rb];
        }
        else if (address.Count(ch => ch == ':') == 1 && int.TryParse(address[(address.IndexOf(':') + 1)..], out var p4))
        {
            port = p4; address = address[..address.IndexOf(':')];
        }

        string? seen = null;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert == null) return false;
                    seen = RemoteConst.Sha256Hex(cert.GetRawCertData());
                    return true;
                },
            },
        };
        JsonObject? reply;
        try
        {
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            var body = new StringContent(JsonSerializer.Serialize(new { code, id = SelfId, name = SelfName }), Encoding.UTF8, "application/json");
            using var r = await http.PostAsync($"https://{HostPart(address)}:{port}/rnw/pair", body);
            reply = JsonNode.Parse(await r.Content.ReadAsStringAsync()) as JsonObject;
            if (!r.IsSuccessStatusCode || reply?["ok"]?.GetValue<bool>() != true)
                return (false, reply?["message"]?.ToString() ?? $"Pairing failed ({(int)r.StatusCode}).", null);
        }
        catch (Exception ex)
        {
            Log.Warn($"Pairing with {PrivacyMask.Pc(address)} failed: {ex.Message}");
            return (false, $"Couldn't reach {address}. Check that Ready Network Watch Companion is running there and that both PCs are on the same network.", null);
        }
        if (seen == null || reply["id"]?.ToString() is not { Length: > 0 } id || reply["key"]?.ToString() is not { Length: > 0 } key)
            return (false, "The other PC answered, but not like a Ready Network Watch Companion.", null);

        var name = reply["name"]?.ToString() is { Length: > 0 } n ? n : address;
        var d = new PairedDevice
        {
            Id = id, Name = name, MachineName = name, Host = address, Port = port, CertHash = seen, Key = key,
            PairedAt = NetUtil.NowMs(), LastSeen = NetUtil.NowMs(), LastAlertId = -1,
        };
        Conn c;
        lock (_gate)
        {
            if (_data.Devices.FirstOrDefault(x => x.Id == id) is { } old)
            {
                d.Name = old.Name;                          // paired again: keep the name the user gave it
                _data.Devices.Remove(old);
                if (_conns.Remove(id, out var oc)) oc.Http.Dispose();
            }
            _data.Devices.Add(d);
            _conns[id] = c = new Conn { Http = MakeClient(d) };
            Save();
        }
        Log.Info($"Paired with {PrivacyMask.Pc(name)} at {PrivacyMask.Pc(address)}");
        await PollOne(d, c);
        return (true, $"Paired with {name}. Click it under Monitored PCs to see its traffic.", id);
    }

    // ------------------------------------------------------------------ relaying the dashboard's requests

    /// <summary>Answers a dashboard request with the selected PC's data (same API, fetched from its companion).</summary>
    public async Task ForwardAsync(HttpContext ctx, string id)
    {
        if (Get(id) is not { } got)
        {
            await Reply(ctx, 404, new { ok = false, gone = true, message = "That PC is no longer paired with this one." });
            return;
        }
        var (d, c) = got;
        var path = ctx.Request.Path.Value ?? "/api";
        var query = string.Join("&", ctx.Request.Query.Where(q => q.Key != "pc")
            .SelectMany(q => q.Value.Select(v => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(v ?? "")}")));
        using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), "/rnw" + path + (query.Length > 0 ? "?" + query : ""));
        if (!HttpMethods.IsGet(ctx.Request.Method))
        {
            req.Content = new StreamContent(ctx.Request.Body);
            req.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var ct) ? ct : new MediaTypeHeaderValue("application/json");
        }
        bool slow = path is "/api/report" or "/api/app" or "/api/search" or "/api/export.csv";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(slow ? 120 : 20));
        HttpResponseMessage resp;
        try { resp = await c.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token); }
        catch (Exception ex) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            lock (_gate) { c.Error = ex is TaskCanceledException ? "No answer" : ex.InnerException?.Message ?? ex.Message; c.LastOk = null; }
            await Reply(ctx, 502, new { ok = false, offline = true, message = $"{d.Name} isn't answering. It keeps recording on its own; its data shows here again when it's back on the network." });
            return;
        }
        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                lock (_gate) { c.Revoked = true; c.LastOk = null; }
                await Reply(ctx, 502, new { ok = false, revoked = true, message = $"{d.Name} no longer accepts this PC. Remove it from Monitored PCs and pair again." });
                return;
            }
            lock (_gate) c.LastOk = DateTime.UtcNow;
            ctx.Response.StatusCode = (int)resp.StatusCode;
            if (resp.Content.Headers.ContentType is { } rct) ctx.Response.ContentType = rct.ToString();
            if (resp.Content.Headers.ContentDisposition is { } cd) ctx.Response.Headers.ContentDisposition = cd.ToString();
            try { await resp.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted); } catch (OperationCanceledException) { }
        }
    }

    private static Task Reply(HttpContext ctx, int status, object body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(body));
    }

    /// <summary>Gets a paired PC ready to receive a speed test: turns on its receiver and returns its address and code.</summary>
    public async Task<(bool ok, string? message, string? host, string? code)> PrepareSpeedTestAsync(string id)
    {
        if (Get(id) is not { } got) return (false, "That PC is no longer paired.", null, null);
        var (d, c) = got;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using (var r = await c.Http.PostAsync("/rnw/api/speedtest/receiver",
                       new StringContent("{\"on\":true}", Encoding.UTF8, "application/json"), cts.Token))
            {
                var o = JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token));
                if (o?["ok"]?.GetValue<bool>() != true) return (false, o?["message"]?.ToString() ?? $"{d.Name} couldn't get ready for the test.", null, null);
            }
            var st = JsonNode.Parse(await c.Http.GetStringAsync("/rnw/api/speedtest", cts.Token));
            var code = st?["receiver"]?["code"]?.ToString();
            return code is { Length: 6 } ? (true, null, d.Host, code) : (false, $"{d.Name} didn't start listening for the test.", null, null);
        }
        catch (Exception ex) { return (false, $"{d.Name} isn't answering ({ex.Message}).", null, null); }
    }

    private void Save()
    {
        _lastSave = DateTime.UtcNow;
        try { RemoteConst.SaveJson(DeviceData.FilePath, _data); } catch (Exception ex) { Log.Error("Saving devices.json failed", ex); }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            Save();
            foreach (var c in _conns.Values) c.Http.Dispose();
        }
    }
}
