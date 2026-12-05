using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace ReadyNetworkWatch.Core;

/// <summary>One finished speed test (stored in the history database).</summary>
public sealed class SpeedTestResult
{
    public long Id { get; set; }
    public long T { get; set; }                 // unix ms
    public string Kind { get; set; } = "";      // internet | local | peer
    public string? Adapter { get; set; }        // "Wi-Fi"
    public string? AdapterKind { get; set; }    // wifi | ethernet | vpn | …
    public string? Network { get; set; }        // "Home-5G"
    public string? Server { get; set; }         // M-Lab site, router address or the other PC
    public double DownBps { get; set; }
    public double UpBps { get; set; }
    public double? PingMs { get; set; }         // idle latency
    public double? LoadedPingMs { get; set; }   // latency while the connection is busy (internet test)
    public double? JitterMs { get; set; }
    public double? LossPct { get; set; }
    public double LinkBps { get; set; }         // the adapter's negotiated link speed
    public int? Signal { get; set; }            // Wi-Fi signal quality 0–100
    public string? Detail { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Speed tests, run by the engine one at a time:
///  • internet — M-Lab's open NDT7 test (download then upload, about 10 seconds each, to a nearby M-Lab server). M-Lab
///    publishes each test's results, including this connection's public IP address, so it needs the user's consent;
///  • local — each Wi-Fi and Ethernet adapter: link speed, Wi-Fi signal and band, and latency, jitter and packet loss to
///    the router (30 pings over 3 seconds); nothing leaves the local network;
///  • peer — real throughput across the local network to another PC running Ready Network Watch whose
///    "Receive a LAN speed test" is switched on (TCP port 47810, for 15 minutes, local subnet only, one-time code).
/// Demo mode simulates all three.
/// </summary>
public sealed class SpeedTester : IDisposable
{
    public const int PeerPort = 47810;
    public const int InternetPerDay = 20;          // M-Lab allows 40 interactive tests a day; stay well under
    private const string FirewallRule = "Ready Network Watch - LAN speed test";

    private readonly TrafficEngine _engine;
    private readonly object _gate = new();
    private Progress? _cur;
    private CancellationTokenSource? _cts;
    private Receiver? _rx;

    private static readonly string Version = typeof(SpeedTester).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    private static readonly string UserAgent = $"ReadyNetworkWatch/{Version} (Windows; ndt7)";

    public SpeedTester(TrafficEngine engine)
    {
        _engine = engine;
        // A receiver left on by a crash would leave its firewall rule behind.
        if (!engine.Demo && File.Exists(RuleMarker)) ThreadPool.QueueUserWorkItem(_ => RemoveFirewallRule());
    }

    private bool Demo => _engine.Demo;
    private static string RuleMarker => Path.Combine(AppPaths.DataDir, "lan-test-rule.txt");

    public sealed class Progress
    {
        public string Kind { get; set; } = "";
        public string Phase { get; set; } = "start";        // locate | ping | download | upload | done | error | cancelled
        public string Label { get; set; } = "Starting…";
        public double Pct { get; set; }
        public double NowBps { get; set; }
        public List<double> Down { get; set; } = new();     // live samples (bits/s, every 250 ms)
        public List<double> Up { get; set; } = new();
        public List<double> Pings { get; set; } = new();    // local test: each reply in ms
        public List<SpeedTestResult> Results { get; set; } = new();
        public string? Server { get; set; }
        public string? Adapter { get; set; }
        public string? Error { get; set; }
        public long Started { get; set; } = NetUtil.NowMs();
        public long? Ended { get; set; }
        public bool Running => Ended == null;
    }

    // ------------------------------------------------------------------ state for the UI

    public object State()
    {
        Progress? cur;
        lock (_gate) cur = _cur;
        var history = _engine.Store.GetSpeedTests(60);
        return new
        {
            running = cur?.Running == true,
            current = cur == null ? null : new
            {
                kind = cur.Kind, phase = cur.Phase, label = cur.Label, pct = cur.Pct, now = cur.NowBps, server = cur.Server, adapter = cur.Adapter,
                down = cur.Down.TakeLast(80).ToArray(), up = cur.Up.TakeLast(80).ToArray(), pings = cur.Pings.TakeLast(60).ToArray(), error = cur.Error, started = cur.Started, ended = cur.Ended,
                results = cur.Results.Select(Dto).ToList(),
            },
            history = history.Select(Dto).ToList(),
            adapters = Adapters().Select(AdapterDto).ToList(),
            receiver = _rx is { } r && r.Until > DateTime.UtcNow
                ? new { on = true, code = r.Code, port = PeerPort, until = NetUtil.UnixMs(r.Until), ips = Demo ? new List<string> { "192.168.1.23" } : LocalIps(), firewall = r.FirewallNote }
                : (object)new { on = false },
            consent = _engine.Settings.SpeedTestConsent,
            internetToday = history.Count(h => h.Kind == "internet" && h.Error == null && h.T > NetUtil.NowMs() - 86_400_000),
            internetLimit = InternetPerDay,
            elevated = _engine.Elevated, demo = Demo,
        };
    }

    public static object Dto(SpeedTestResult r) => new
    {
        id = r.Id, t = r.T, kind = r.Kind, adapter = r.Adapter, adapterKind = r.AdapterKind, network = r.Network, server = r.Server,
        down = r.DownBps, up = r.UpBps, ping = r.PingMs, loadedPing = r.LoadedPingMs, jitter = r.JitterMs, loss = r.LossPct,
        link = r.LinkBps, signal = r.Signal, detail = r.Detail, error = r.Error,
    };

    public static object AdapterDto(NetAdapter a) => new
    {
        id = a.Id, name = a.Name, desc = a.Description, kind = a.Kind, kindLabel = NetworkInfo.KindLabel(a.Kind), network = a.Network,
        link = a.LinkBps, ipv4 = a.Ipv4, ipv6 = a.Ipv6.Take(2), gateway = a.Gateway, dns = a.Dns,
        wifi = a.Wifi == null ? null : new
        {
            ssid = a.Wifi.Ssid, signal = a.Wifi.Signal, rssi = a.Wifi.Rssi, phy = a.Wifi.Phy, channel = a.Wifi.Channel, band = a.Wifi.Band,
            rx = a.Wifi.RxBps, tx = a.Wifi.TxBps, access = a.Wifi.Access,
        },
    };

    private List<NetAdapter> Adapters() => Demo ? DemoAdapters() : NetworkInfo.Adapters().Where(a => a.Kind is not ("virtual" or "loopback")).ToList();

    private static List<string> LocalIps() => NetworkInfo.Adapters().Where(a => a.Kind is "wifi" or "ethernet" && a.Gateway != null)
        .SelectMany(a => a.Ipv4).ToList();

    // ------------------------------------------------------------------ start / cancel

    public (bool ok, string? message) Start(string kind, string? adapterId, string? peer, string? code)
    {
        if (kind is not ("internet" or "local" or "peer")) return (false, "Unknown test.");
        NetAdapter? adapter = null;
        if (!string.IsNullOrEmpty(adapterId))
        {
            adapter = Adapters().FirstOrDefault(a => a.Id == adapterId);
            if (adapter == null) return (false, "That network adapter isn't connected any more.");
        }
        if (kind == "internet")
        {
            if (!_engine.Settings.SpeedTestConsent) return (false, "consent");
            int today = _engine.Store.GetSpeedTests(200).Count(h => h.Kind == "internet" && h.Error == null && h.T > NetUtil.NowMs() - 86_400_000);
            if (today >= InternetPerDay) return (false, $"That's {InternetPerDay} internet tests in the last 24 hours, the most Ready Network Watch runs a day (M-Lab asks apps to keep tests occasional). Try again later.");
            if (adapter != null && !adapter.Ipv4.Any() && !adapter.Ipv6.Any()) return (false, $"{adapter.Name} has no IP address.");
        }
        if (kind == "peer")
        {
            peer = (peer ?? "").Trim();
            code = new string((code ?? "").Where(char.IsAsciiDigit).ToArray());
            if (peer.Length == 0) return (false, "Enter the other PC's name or IP address.");
            if (code.Length != 6) return (false, "Enter the 6-digit code shown on the other PC.");
        }
        lock (_gate)
        {
            if (_cur?.Running == true) return (false, "A speed test is already running.");
            _cur = new Progress { Kind = kind, Adapter = adapter?.Name };
            _cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        }
        var p = _cur!; var ct = _cts!.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                List<SpeedTestResult> results = kind switch
                {
                    "internet" => new() { Demo ? await DemoInternet(p, adapter, ct) : await Internet(p, adapter, ct) },
                    "local" => Demo ? await DemoLocal(p, adapter, ct) : await Local(p, adapter, ct),
                    _ => new() { Demo ? await DemoPeer(p, peer!, ct) : await Peer(p, peer!, code!, ct) },
                };
                foreach (var r in results)
                {
                    r.T = NetUtil.NowMs();
                    try { r.Id = _engine.Store.AddSpeedTest(r); } catch (Exception ex) { Log.Error("Saving a speed test failed", ex); }
                }
                lock (_gate) { p.Results = results; p.Phase = "done"; p.Label = "Done"; p.Pct = 1; p.NowBps = 0; p.Ended = NetUtil.NowMs(); }
            }
            catch (Exception ex)
            {
                bool cancelled = ct.IsCancellationRequested && ex is OperationCanceledException && p.Phase != "error";
                var msg = cancelled ? "Stopped." : Friendly(ex);
                Log.Warn($"Speed test ({kind}) failed: {ex.Message}");
                if (!cancelled && kind == "internet")
                    try { _engine.Store.AddSpeedTest(new SpeedTestResult { T = NetUtil.NowMs(), Kind = kind, Adapter = adapter?.Name, AdapterKind = adapter?.Kind, Server = p.Server, Error = msg }); } catch { }
                lock (_gate) { p.Phase = cancelled ? "cancelled" : "error"; p.Error = msg; p.Label = msg; p.NowBps = 0; p.Ended = NetUtil.NowMs(); }
            }
        });
        return (true, null);
    }

    public void Cancel()
    {
        lock (_gate) _cts?.Cancel();
    }

    private static string Friendly(Exception ex) => ex switch
    {
        HttpRequestException h when h.InnerException is SocketException s => $"Couldn't reach the test server ({s.SocketErrorCode}).",
        SocketException s when s.SocketErrorCode == SocketError.ConnectionRefused => "The other PC refused the connection. Is \"Receive a LAN speed test\" switched on there?",
        SocketException s when s.SocketErrorCode is SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable => "The other PC didn't answer. Check the name or address, and that both PCs are on the same network.",
        SocketException s when s.SocketErrorCode == SocketError.HostNotFound => "That PC name wasn't found on the network. Try its IP address.",
        OperationCanceledException => "The test timed out.",
        _ => ex.Message,
    };

    private void Set(Progress p, Action<Progress> change) { lock (_gate) change(p); }

    private void Sample(Progress p, bool up, double bps)
    {
        lock (_gate)
        {
            p.NowBps = bps;
            var list = up ? p.Up : p.Down;
            list.Add(bps);
            if (list.Count > 200) list.RemoveAt(0);
        }
    }

    // ------------------------------------------------------------------ internet (M-Lab NDT7)

    private sealed record MlabServer(string Machine, string? City, string? Country, Uri Download, Uri Upload)
    {
        public string Label => string.Join(", ", new[] { City, Country }.Where(x => !string.IsNullOrEmpty(x))) is { Length: > 0 } place ? $"M-Lab, {place}" : $"M-Lab {Machine}";
    }

    private async Task<SpeedTestResult> Internet(Progress p, NetAdapter? adapter, CancellationToken ct)
    {
        IPAddress? bind = null;
        if (adapter != null)
            bind = adapter.Ipv4.Select(IPAddress.Parse).FirstOrDefault() ?? adapter.Ipv6.Select(IPAddress.Parse).FirstOrDefault();
        Set(p, x => { x.Phase = "locate"; x.Label = "Finding a nearby test server…"; x.Pct = 0.02; });
        var server = await Locate(bind, ct);
        Set(p, x => { x.Server = server.Label; x.Phase = "download"; x.Label = "Testing download…"; x.Pct = 0.05; });

        var down = await NdtDownload(p, server.Download, bind, ct);
        Set(p, x => { x.Phase = "upload"; x.Label = "Testing upload…"; x.Pct = 0.5; x.NowBps = 0; });
        var up = await NdtUpload(p, server.Upload, bind, ct);

        var used = adapter ?? AdapterFor(down.local);
        return new SpeedTestResult
        {
            Kind = "internet", Adapter = used?.Name, AdapterKind = used?.Kind, Network = used?.Network, Server = server.Label,
            DownBps = down.bps, UpBps = up, PingMs = down.minRttMs, LoadedPingMs = down.rttMs, LinkBps = used?.LinkBps ?? 0,
            Signal = used?.Wifi?.Signal is > 0 ? used.Wifi.Signal : null,
            Detail = "M-Lab NDT7" + (adapter != null ? $" · over {adapter.Name}" : ""),
        };
    }

    private static NetAdapter? AdapterFor(IPAddress? local)
    {
        if (local == null) return null;
        var s = local.ToString();
        return NetworkInfo.Adapters().FirstOrDefault(a => a.Ipv4.Contains(s) || a.Ipv6.Contains(s));
    }

    /// <summary>Connections that start from one adapter's address when testing a specific adapter.</summary>
    private static SocketsHttpHandler Handler(IPAddress? bind, Action<IPAddress?>? localSeen = null) => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (ctx, ct) =>
        {
            Socket? s = null;
            try
            {
                if (bind == null)
                {
                    s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await s.ConnectAsync(ctx.DnsEndPoint, ct);
                }
                else
                {
                    var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, bind.AddressFamily, ct);
                    if (addrs.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
                    s = new Socket(bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    s.Bind(new IPEndPoint(bind, 0));
                    await s.ConnectAsync(new IPEndPoint(addrs[0], ctx.DnsEndPoint.Port), ct);
                }
                localSeen?.Invoke((s.LocalEndPoint as IPEndPoint)?.Address is { } la ? NetUtil.Normalize(la) : null);
                return new NetworkStream(s, ownsSocket: true);
            }
            catch { s?.Dispose(); throw; }
        },
    };

    private async Task<MlabServer> Locate(IPAddress? bind, CancellationToken ct)
    {
        using var http = new HttpClient(Handler(bind)) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var url = $"https://locate.measurementlab.net/v2/nearest/ndt/ndt7?client_name=ready-network-watch&client_version={Version}";
        using var resp = await http.GetAsync(url, ct);
        if (resp.StatusCode == HttpStatusCode.NoContent) throw new InvalidOperationException("M-Lab has no free test servers right now. Try again in a few minutes.");
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"M-Lab's server finder answered {(int)resp.StatusCode} {resp.ReasonPhrase}.");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            throw new InvalidOperationException("M-Lab's server finder returned no servers.");
        var r = results[0];
        string? S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var urls = r.GetProperty("urls");
        var dl = S(urls, "wss:///ndt/v7/download"); var ul = S(urls, "wss:///ndt/v7/upload");
        if (dl == null || ul == null) throw new InvalidOperationException("M-Lab's server finder returned no secure test address.");
        r.TryGetProperty("location", out var loc);
        return new MlabServer(S(r, "machine") ?? "server", loc.ValueKind == JsonValueKind.Object ? S(loc, "city") : null,
            loc.ValueKind == JsonValueKind.Object ? S(loc, "country") : null, new Uri(dl), new Uri(ul));
    }

    private static async Task<(ClientWebSocket ws, HttpMessageInvoker invoker)> Open(Uri url, IPAddress? bind, Action<IPAddress?> localSeen, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("net.measurementlab.ndt.v7");
        ws.Options.SetRequestHeader("User-Agent", UserAgent);
        ws.Options.KeepAliveInterval = TimeSpan.Zero;
        var invoker = new HttpMessageInvoker(Handler(bind, localSeen));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await ws.ConnectAsync(url, invoker, timeout.Token); }
        catch { ws.Dispose(); invoker.Dispose(); throw; }
        return (ws, invoker);
    }

    private static async Task CloseQuietly(ClientWebSocket ws)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { }
    }

    /// <summary>The download half: the server sends for up to ten seconds; speed is bytes received over that time.</summary>
    private async Task<(double bps, double? minRttMs, double? rttMs, IPAddress? local)> NdtDownload(Progress p, Uri url, IPAddress? bind, CancellationToken ct)
    {
        IPAddress? local = null;
        var (ws, inv) = await Open(url, bind, a => local = a, ct);
        using var wsScope = ws; using var invScope = inv;
        var buf = new byte[1 << 17];
        using var text = new MemoryStream();
        long total = 0, lastTotal = 0;
        double lastT = 0, lastByte = 0;
        double? minRtt = null; var rtts = new List<double>();
        var sw = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(13));
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf.AsMemory(), limit.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                double t = sw.Elapsed.TotalSeconds;
                if (r.MessageType == WebSocketMessageType.Binary) { total += r.Count; lastByte = t; }
                else
                {
                    text.Write(buf, 0, r.Count);
                    if (r.EndOfMessage)
                    {
                        if (TcpInfo(text.ToArray()) is { } ti)
                        {
                            if (ti.minRtt > 0) minRtt = ti.minRtt / 1000.0;
                            if (ti.rtt > 0 && t > 1) rtts.Add(ti.rtt / 1000.0);
                        }
                        text.SetLength(0);
                    }
                }
                if (t - lastT >= 0.25)
                {
                    Sample(p, false, (total - lastTotal) * 8 / (t - lastT));
                    Set(p, x => x.Pct = 0.05 + 0.45 * Math.Min(1, t / 10));
                    lastT = t; lastTotal = total;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && total > 0) { }   // the 13-second limit
        catch (WebSocketException) when (total > 0) { }                                          // the server just hung up
        await CloseQuietly(ws);
        if (total == 0 || lastByte <= 0) throw new InvalidOperationException("The download test received no data.");
        return (total * 8 / lastByte, minRtt, rtts.Count > 0 ? rtts.Average() : null, local);
    }

    /// <summary>The upload half: send random data for ten seconds; the server reports how much arrived.</summary>
    private async Task<double> NdtUpload(Progress p, Uri url, IPAddress? bind, CancellationToken ct)
    {
        var (ws, inv) = await Open(url, bind, a => { }, ct);
        using var wsScope = ws; using var invScope = inv;
        var payload = RandomNumberGenerator.GetBytes(1 << 20);
        long sent = 0, lastSent = 0, serverBytes = 0;
        double serverSecs = 0, lastT = 0;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(14));
        var reader = Task.Run(async () =>
        {
            var b = new byte[1 << 16];
            using var text = new MemoryStream();
            try
            {
                while (ws.State is WebSocketState.Open or WebSocketState.CloseSent)
                {
                    var r = await ws.ReceiveAsync(b.AsMemory(), limit.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    if (r.MessageType != WebSocketMessageType.Text) continue;
                    text.Write(b, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    if (AppInfo(text.ToArray()) is { } ai && ai.us > 0) { Interlocked.Exchange(ref serverBytes, ai.bytes); serverSecs = ai.us / 1e6; }
                    text.SetLength(0);
                }
            }
            catch { }
        });
        int size = 1 << 13;
        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed.TotalSeconds < 10 && ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(payload.AsMemory(0, size), WebSocketMessageType.Binary, true, limit.Token);
                sent += size;
                if (size < payload.Length && size < sent / 16) size *= 2;
                double t = sw.Elapsed.TotalSeconds;
                if (t - lastT >= 0.25)
                {
                    long sb = Interlocked.Read(ref serverBytes);
                    // Prefer what the server says arrived; what was handed to the socket runs ahead at first.
                    Sample(p, true, sb > 0 && serverSecs > 0 ? sb * 8 / serverSecs : (sent - lastSent) * 8 / (t - lastT));
                    Set(p, x => x.Pct = 0.5 + 0.45 * Math.Min(1, t / 10));
                    lastT = t; lastSent = sent;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && sent > 0) { }
        catch (WebSocketException) when (sent > 0) { }
        double elapsed = sw.Elapsed.TotalSeconds;
        await CloseQuietly(ws);
        try { await reader.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        long final = Interlocked.Read(ref serverBytes);
        if (final > 0 && serverSecs > 0) return final * 8 / serverSecs;
        if (sent == 0) throw new InvalidOperationException("The upload test couldn't send any data.");
        return sent * 8 / elapsed;
    }

    private static (long minRtt, long rtt)? TcpInfo(byte[] json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            if (!d.RootElement.TryGetProperty("TCPInfo", out var ti)) return null;
            long G(string k) => ti.TryGetProperty(k, out var v) && v.TryGetInt64(out var x) ? x : 0;
            return (G("MinRTT"), G("RTT"));
        }
        catch { return null; }
    }

    private static (long bytes, long us)? AppInfo(byte[] json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            if (!d.RootElement.TryGetProperty("AppInfo", out var ai)) return null;
            long G(string k) => ai.TryGetProperty(k, out var v) && v.TryGetInt64(out var x) ? x : 0;
            return (G("NumBytes"), G("ElapsedTime"));
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ local network (link, Wi-Fi, router latency)

    private async Task<List<SpeedTestResult>> Local(Progress p, NetAdapter? only, CancellationToken ct)
    {
        NetworkInfo.Refresh();
        var targets = only != null ? new List<NetAdapter> { only }
            : NetworkInfo.Adapters().Where(a => a.Kind is "wifi" or "ethernet" && a.Gateway != null).ToList();
        if (targets.Count == 0) throw new InvalidOperationException("No Wi-Fi or Ethernet connection with a router was found.");
        var results = new List<SpeedTestResult>();
        for (int i = 0; i < targets.Count; i++)
        {
            var a = NetworkInfo.Adapters(TimeSpan.Zero).FirstOrDefault(x => x.Id == targets[i].Id) ?? targets[i];
            int idx = i;
            Set(p, x => { x.Phase = "ping"; x.Adapter = a.Name; x.Server = a.Gateway; x.Label = $"Checking {a.Name} ({NetworkInfo.KindLabel(a.Kind)})…"; x.Pct = (double)idx / targets.Count; });
            var r = new SpeedTestResult
            {
                Kind = "local", Adapter = a.Name, AdapterKind = a.Kind, Network = a.Network, Server = a.Gateway is { } g ? $"Router {g}" : null,
                LinkBps = a.LinkBps, Signal = a.Wifi?.Signal is > 0 ? a.Wifi.Signal : null, Detail = LinkDetail(a),
            };
            if (a.Gateway != null && IPAddress.TryParse(a.Gateway, out var gw))
            {
                var src = a.Ipv4.Select(IPAddress.Parse).FirstOrDefault(x => x.AddressFamily == gw.AddressFamily);
                var (avg, jitter, loss, min) = await PingSeries(gw, 30, 100, ct, (done, last) =>
                {
                    Set(p, x => { x.Pct = (idx + done / 30.0) / targets.Count; x.NowBps = 0; });
                    if (last is { } ms) Set(p, x => { x.Pings.Add(ms); if (x.Pings.Count > 200) x.Pings.RemoveAt(0); });
                });
                r.PingMs = avg; r.JitterMs = jitter; r.LossPct = loss;
                if (avg == null) r.Error = "The router didn't answer pings (some routers ignore them).";
            }
            else r.Error = "No router (default gateway) on this connection.";
            results.Add(r);
        }
        return results;
    }

    private static string LinkDetail(NetAdapter a)
    {
        if (a.Wifi is { } w)
        {
            if (w.Access == "denied") return "Wi-Fi details hidden: turn on \"Let desktop apps access your location\" in Windows Settings → Privacy & security → Location to see signal and band.";
            var parts = new List<string?> { w.Phy, w.Band, w.Channel is > 0 ? $"channel {w.Channel}" : null, w.Rssi is { } rssi and < 0 ? $"{rssi} dBm" : null,
                w.RxBps > 0 ? $"link {Mbps(w.RxBps)} down / {Mbps(w.TxBps)} up" : null };
            return string.Join(" · ", parts.Where(x => !string.IsNullOrEmpty(x)));
        }
        return a.LinkBps > 0 ? $"{Mbps(a.LinkBps)} link" : "";
    }

    private static string Mbps(double bps) => bps >= 1e9 ? $"{bps / 1e9:0.#} Gbps" : $"{bps / 1e6:0} Mbps";

    /// <summary>Pings <paramref name="target"/> n times, every <paramref name="gapMs"/>: average, jitter (mean change between replies), loss %, minimum.</summary>
    private static async Task<(double? avg, double? jitter, double loss, double? min)> PingSeries(IPAddress target, int n, int gapMs, CancellationToken ct, Action<int, double?> step)
    {
        var times = new List<double>();
        int lost = 0;
        using var ping = new Ping();
        var data = new byte[32];
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            double? ms = null;
            try
            {
                var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(1), data, null, ct);
                // Windows reports whole milliseconds (0 on a fast LAN), so time the reply here for sub-millisecond detail.
                if (reply.Status == IPStatus.Success) ms = Math.Min(sw.Elapsed.TotalMilliseconds, reply.RoundtripTime + 1.0);
                else lost++;
            }
            catch (PingException) { lost++; }
            if (ms != null) times.Add(Math.Max(0.1, ms.Value));
            step(i + 1, ms);
            var wait = gapMs - (int)sw.ElapsedMilliseconds;
            if (wait > 0 && i < n - 1) await Task.Delay(wait, ct);
        }
        if (times.Count == 0) return (null, null, 100, null);
        double jitter = times.Count > 1 ? times.Zip(times.Skip(1), (a, b) => Math.Abs(b - a)).Average() : 0;
        return (times.Average(), jitter, 100.0 * lost / n, times.Min());
    }

    // ------------------------------------------------------------------ PC to PC (LAN throughput)

    private static readonly byte[] Magic = "RNWT"u8.ToArray();

    private async Task<SpeedTestResult> Peer(Progress p, string peer, string code, CancellationToken ct)
    {
        Set(p, x => { x.Phase = "locate"; x.Label = $"Connecting to {peer}…"; x.Server = peer; x.Pct = 0.02; });
        var addrs = IPAddress.TryParse(peer, out var direct) ? new[] { direct } : await Dns.GetHostAddressesAsync(peer, ct);
        var target = addrs.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault()
            ?? throw new SocketException((int)SocketError.HostNotFound);
        var ep = new IPEndPoint(target, PeerPort);

        // Latency: time to open a connection (a few times, best of).
        var connects = new List<double>();
        IPAddress? local = null;
        for (int i = 0; i < 3; i++)
        {
            var sw = Stopwatch.StartNew();
            using var s = await Connect(ep, ct);
            connects.Add(sw.Elapsed.TotalMilliseconds);
            local = (s.LocalEndPoint as IPEndPoint)?.Address;
            await s.SendAsync(Header('P', code, 0), ct);
        }

        Set(p, x => { x.Phase = "download"; x.Label = $"Receiving from {peer}…"; x.Pct = 0.05; });
        double down;
        using (var s = await Connect(ep, ct))
        {
            await s.SendAsync(Header('D', code, 6), ct);
            var buf = new byte[1 << 17];
            long total = 0, lastTotal = 0; double lastT = 0, lastByte = 0;
            var sw = Stopwatch.StartNew();
            while (true)
            {
                int n = await s.ReceiveAsync(buf, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
                if (n == 0) break;
                total += n; double t = sw.Elapsed.TotalSeconds; lastByte = t;
                if (t - lastT >= 0.25) { Sample(p, false, (total - lastTotal) * 8 / (t - lastT)); Set(p, x => x.Pct = 0.05 + 0.45 * Math.Min(1, t / 6)); lastT = t; lastTotal = total; }
                if (t > 9) break;
            }
            if (total == 0) throw new InvalidOperationException("The other PC sent nothing. Check the code shown there.");
            down = total * 8 / Math.Max(0.1, lastByte);
        }

        Set(p, x => { x.Phase = "upload"; x.Label = $"Sending to {peer}…"; x.Pct = 0.5; x.NowBps = 0; });
        double up;
        using (var s = await Connect(ep, ct))
        {
            await s.SendAsync(Header('U', code, 6), ct);
            var payload = RandomNumberGenerator.GetBytes(1 << 16);
            long sent = 0, lastSent = 0; double lastT = 0;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 6)
            {
                sent += await s.SendAsync(payload, ct);
                double t = sw.Elapsed.TotalSeconds;
                if (t - lastT >= 0.25) { Sample(p, true, (sent - lastSent) * 8 / (t - lastT)); Set(p, x => x.Pct = 0.5 + 0.45 * Math.Min(1, t / 6)); lastT = t; lastSent = sent; }
            }
            s.Shutdown(SocketShutdown.Send);
            // The other PC answers with what arrived and over how long (two 64-bit numbers).
            var reply = new byte[16]; int got = 0;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(8));
            while (got < 16) { int n = await s.ReceiveAsync(reply.AsMemory(got), wait.Token); if (n == 0) break; got += n; }
            long rxBytes = got == 16 ? BitConverter.ToInt64(reply, 0) : 0, rxUs = got == 16 ? BitConverter.ToInt64(reply, 8) : 0;
            up = rxBytes > 0 && rxUs > 0 ? rxBytes * 8 / (rxUs / 1e6) : sent * 8 / sw.Elapsed.TotalSeconds;
        }

        var a = AdapterFor(local is null ? null : NetUtil.Normalize(local));
        return new SpeedTestResult
        {
            Kind = "peer", Adapter = a?.Name, AdapterKind = a?.Kind, Network = a?.Network, Server = $"{peer}" + (peer != target.ToString() ? $" ({target})" : ""),
            DownBps = down, UpBps = up, PingMs = connects.Min(), LinkBps = a?.LinkBps ?? 0, Signal = a?.Wifi?.Signal is > 0 ? a.Wifi.Signal : null,
            Detail = a != null ? LinkDetail(a) : null,
        };
    }

    private static async Task<Socket> Connect(IPEndPoint ep, CancellationToken ct)
    {
        var s = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(5));
        try { await s.ConnectAsync(ep, t.Token); return s; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { s.Dispose(); throw new SocketException((int)SocketError.TimedOut); }
        catch { s.Dispose(); throw; }
    }

    /// <summary>"RNWT", version 1, the mode (P ping, D download, U upload), the 6-digit code and the seconds to run.</summary>
    private static byte[] Header(char mode, string code, int seconds)
    {
        var h = new byte[16];
        Magic.CopyTo(h, 0);
        h[4] = 1; h[5] = (byte)mode;
        System.Text.Encoding.ASCII.GetBytes(code, 0, 6, h, 6);
        BitConverter.GetBytes(seconds).CopyTo(h, 12);
        return h;
    }

    /// <summary>Lets another PC test against this one for 15 minutes.</summary>
    public (bool ok, string message) StartReceiver()
    {
        lock (_gate)
        {
            if (_rx is { } old && old.Until > DateTime.UtcNow) return (true, "Already receiving.");
            _rx?.Dispose();
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            string? note = null;
            if (!Demo)
            {
                if (_engine.Elevated)
                {
                    var exe = Environment.ProcessPath ?? "";
                    Firewall.Run($"advfirewall firewall delete rule name=\"{FirewallRule}\"");
                    var r = Firewall.Run($"advfirewall firewall add rule name=\"{FirewallRule}\" dir=in action=allow protocol=TCP localport={PeerPort} remoteip=localsubnet program=\"{exe}\" enable=yes");
                    if (r.ok) File.WriteAllText(RuleMarker, FirewallRule);
                    else note = "Couldn't add the temporary firewall rule: " + r.message;
                }
                else note = "Not running as administrator, so no firewall rule was added. Windows may ask whether to allow Ready Network Watch on private networks.";
            }
            try
            {
                _rx = new Receiver(code, Demo, () => { lock (_gate) { _rx = null; } if (!Demo) RemoveFirewallRule(); }) { FirewallNote = note };
            }
            catch (Exception ex)
            {
                if (!Demo) RemoveFirewallRule();
                return (false, $"Couldn't listen on port {PeerPort}: {ex.Message}");
            }
            return (true, $"Receiving for 15 minutes. On the other PC, enter this PC's address and the code {code}.");
        }
    }

    public void StopReceiver()
    {
        Receiver? rx;
        lock (_gate) { rx = _rx; _rx = null; }
        rx?.Dispose();
    }

    private static void RemoveFirewallRule()
    {
        try
        {
            Firewall.Run($"advfirewall firewall delete rule name=\"{FirewallRule}\"");
            File.Delete(RuleMarker);
        }
        catch { }
    }

    /// <summary>The listening side of the PC-to-PC test. Stops by itself after 15 minutes or 20 wrong codes.</summary>
    private sealed class Receiver : IDisposable
    {
        public string Code { get; }
        public DateTime Until { get; } = DateTime.UtcNow.AddMinutes(15);
        public string? FirewallNote { get; init; }
        private readonly TcpListener? _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Action _stopped;
        private int _bad, _disposed;

        public Receiver(string code, bool demo, Action stopped)
        {
            Code = code;
            _stopped = stopped;
            _cts.CancelAfter(TimeSpan.FromMinutes(15));
            _cts.Token.Register(() => Dispose());
            if (demo) return;
            _listener = new TcpListener(IPAddress.IPv6Any, PeerPort);
            _listener.Server.DualMode = true;
            _listener.Start();
            _ = AcceptLoop();
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket s;
                try { s = await _listener!.AcceptSocketAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => Serve(s));
            }
        }

        private async Task Serve(Socket s)
        {
            using var sock = s;
            try
            {
                // Only the local network: the firewall rule says so too, but check in case the rule couldn't be added.
                if (s.RemoteEndPoint is IPEndPoint rep && NetUtil.Classify(rep.Address) is not (AddrKind.Private or AddrKind.LinkLocal)) return;
                s.NoDelay = true;
                var h = new byte[16]; int got = 0;
                using var hdr = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                hdr.CancelAfter(TimeSpan.FromSeconds(5));
                while (got < 16) { int n = await s.ReceiveAsync(h.AsMemory(got), hdr.Token); if (n == 0) return; got += n; }
                if (!h.AsSpan(0, 4).SequenceEqual(Magic) || h[4] != 1 || System.Text.Encoding.ASCII.GetString(h, 6, 6) != Code)
                {
                    if (Interlocked.Increment(ref _bad) >= 20) Dispose();
                    return;
                }
                int secs = Math.Clamp(BitConverter.ToInt32(h, 12), 1, 10);
                switch ((char)h[5])
                {
                    case 'D':
                    {
                        var payload = RandomNumberGenerator.GetBytes(1 << 16);
                        var sw = Stopwatch.StartNew();
                        while (sw.Elapsed.TotalSeconds < secs && !_cts.IsCancellationRequested) await s.SendAsync(payload, _cts.Token);
                        s.Shutdown(SocketShutdown.Send);
                        break;
                    }
                    case 'U':
                    {
                        var buf = new byte[1 << 17];
                        long total = 0; Stopwatch? sw = null; double last = 0;
                        using var lim = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        lim.CancelAfter(TimeSpan.FromSeconds(secs + 6));
                        while (true)
                        {
                            int n = await s.ReceiveAsync(buf, lim.Token);
                            if (n == 0) break;
                            sw ??= Stopwatch.StartNew();
                            total += n; last = sw.Elapsed.TotalMilliseconds * 1000;
                        }
                        var reply = new byte[16];
                        BitConverter.GetBytes(total).CopyTo(reply, 0);
                        BitConverter.GetBytes((long)last).CopyTo(reply, 8);
                        await s.SendAsync(reply, _cts.Token);
                        break;
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            try { _cts.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _stopped();
        }
    }

    // ------------------------------------------------------------------ demo mode (simulated)

    private static List<NetAdapter> DemoAdapters() => new()
    {
        new() { Id = "demo-eth", Name = "Ethernet", Description = "Intel(R) Ethernet Controller I225-V", Kind = "ethernet", Network = "Office LAN", Up = true,
                LinkBps = 1_000_000_000, Ipv4 = { "192.168.1.23" }, Gateway = "192.168.1.1", Dns = { "192.168.1.1" } },
        new() { Id = "demo-wifi", Name = "Wi-Fi", Description = "Intel(R) Wi-Fi 6E AX211 160MHz", Kind = "wifi", Network = "Home-5G", Up = true,
                LinkBps = 1_201_000_000, Ipv4 = { "192.168.1.57" }, Gateway = "192.168.1.1", Dns = { "192.168.1.1" },
                Wifi = new WifiInfo { Ssid = "Home-5G", Signal = 84, Rssi = -54, Phy = "Wi-Fi 6 (802.11ax)", Channel = 36, Band = "5 GHz", RxBps = 1_201_000_000, TxBps = 960_000_000 } },
        new() { Id = "demo-vpn", Name = "Work VPN", Description = "WireGuard Tunnel", Kind = "vpn", Network = "Work VPN", Up = true,
                LinkBps = 0, Ipv4 = { "10.8.0.12" }, Gateway = null, Dns = { "10.8.0.1" } },
    };

    /// <summary>Plays a phase of a simulated test: a speed that ramps up and wobbles around <paramref name="target"/>.</summary>
    private async Task<double> Simulate(Progress p, bool up, double target, double seconds, double pct0, double pct1, CancellationToken ct)
    {
        var rng = new Random();
        var samples = new List<double>();
        int steps = (int)(seconds * 4);
        for (int i = 1; i <= steps; i++)
        {
            await Task.Delay(250, ct);
            double ramp = Math.Min(1, i / 6.0);
            double v = target * ramp * (0.9 + 0.2 * rng.NextDouble());
            samples.Add(v);
            Sample(p, up, v);
            Set(p, x => x.Pct = pct0 + (pct1 - pct0) * i / steps);
        }
        return samples.Skip(4).DefaultIfEmpty(target).Average();
    }

    private async Task<SpeedTestResult> DemoInternet(Progress p, NetAdapter? adapter, CancellationToken ct)
    {
        var a = adapter ?? DemoAdapters()[0];
        double scale = a.Kind == "wifi" ? 0.78 : a.Kind == "vpn" ? 0.45 : 1;
        Set(p, x => { x.Phase = "locate"; x.Label = "Finding a nearby test server…"; x.Pct = 0.02; });
        await Task.Delay(600, ct);
        Set(p, x => { x.Server = "M-Lab, Chicago, US (demo)"; x.Phase = "download"; x.Label = "Testing download…"; x.Pct = 0.05; });
        var down = await Simulate(p, false, 412e6 * scale, 8, 0.05, 0.5, ct);
        Set(p, x => { x.Phase = "upload"; x.Label = "Testing upload…"; x.Pct = 0.5; x.NowBps = 0; });
        var up = await Simulate(p, true, 38e6 * scale, 8, 0.5, 0.95, ct);
        return new SpeedTestResult
        {
            Kind = "internet", Adapter = a.Name, AdapterKind = a.Kind, Network = a.Network, Server = "M-Lab, Chicago, US (demo)",
            DownBps = down, UpBps = up, PingMs = a.Kind == "wifi" ? 17.8 : 14.2, LoadedPingMs = a.Kind == "wifi" ? 61.0 : 38.5,
            LinkBps = a.LinkBps, Signal = a.Wifi?.Signal, Detail = "Simulated (demo mode)",
        };
    }

    private async Task<List<SpeedTestResult>> DemoLocal(Progress p, NetAdapter? only, CancellationToken ct)
    {
        var targets = only != null ? new List<NetAdapter> { only } : DemoAdapters().Where(a => a.Kind is "wifi" or "ethernet").ToList();
        var rng = new Random();
        var results = new List<SpeedTestResult>();
        for (int i = 0; i < targets.Count; i++)
        {
            var a = targets[i]; int idx = i;
            Set(p, x => { x.Phase = "ping"; x.Adapter = a.Name; x.Server = a.Gateway; x.Label = $"Checking {a.Name} ({NetworkInfo.KindLabel(a.Kind)})…"; });
            var times = new List<double>();
            for (int k = 0; k < 30; k++)
            {
                await Task.Delay(100, ct);
                double ms = a.Kind == "wifi" ? 3 + rng.NextDouble() * 4 + (rng.NextDouble() < 0.1 ? 12 : 0) : 0.4 + rng.NextDouble() * 0.5;
                times.Add(ms);
                Set(p, x => { x.Pct = (idx + (k + 1) / 30.0) / targets.Count; x.Pings.Add(ms); });
            }
            results.Add(new SpeedTestResult
            {
                Kind = "local", Adapter = a.Name, AdapterKind = a.Kind, Network = a.Network, Server = a.Gateway != null ? $"Router {a.Gateway}" : null,
                LinkBps = a.LinkBps, Signal = a.Wifi?.Signal, Detail = LinkDetail(a),
                PingMs = times.Average(), JitterMs = times.Zip(times.Skip(1), (x, y) => Math.Abs(y - x)).Average(), LossPct = a.Kind == "wifi" ? 3.3 : 0,
            });
        }
        return results;
    }

    private async Task<SpeedTestResult> DemoPeer(Progress p, string peer, CancellationToken ct)
    {
        var a = DemoAdapters()[1];
        Set(p, x => { x.Phase = "locate"; x.Label = $"Connecting to {peer}…"; x.Server = peer; x.Pct = 0.02; });
        await Task.Delay(500, ct);
        Set(p, x => { x.Phase = "download"; x.Label = $"Receiving from {peer}…"; });
        var down = await Simulate(p, false, 640e6, 6, 0.05, 0.5, ct);
        Set(p, x => { x.Phase = "upload"; x.Label = $"Sending to {peer}…"; x.NowBps = 0; });
        var up = await Simulate(p, true, 585e6, 6, 0.5, 0.95, ct);
        return new SpeedTestResult
        {
            Kind = "peer", Adapter = a.Name, AdapterKind = a.Kind, Network = a.Network, Server = peer, DownBps = down, UpBps = up,
            PingMs = 3.1, LinkBps = a.LinkBps, Signal = a.Wifi?.Signal, Detail = LinkDetail(a) + " · simulated (demo mode)",
        };
    }

    public void Dispose()
    {
        Cancel();
        StopReceiver();
    }
}
