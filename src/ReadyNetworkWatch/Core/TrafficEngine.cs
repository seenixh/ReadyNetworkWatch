using System.Net;
using System.Threading.Channels;
using ReadyNetworkWatch.Capture;
using ReadyNetworkWatch.Enrichment;

namespace ReadyNetworkWatch.Core;

/// <summary>
/// Central aggregation: capture sources push events in; the web API reads snapshots out.
/// All mutable state is guarded by one lock; enrichment (geo, DNS, file metadata) runs on background tasks.
/// </summary>
public sealed class TrafficEngine : IDisposable
{
    private readonly object _gate = new();
    public AppSettings Settings { get; }
    public GeoIpService Geo { get; }
    public HostnameResolver Names { get; }
    public ProcessResolver Procs { get; }
    public SignatureChecker Sigs { get; }
    public HistoryStore Store { get; }
    public ThreatLists Threats { get; }
    public string DbPath { get; }

    private readonly Dictionary<FlowKey, Flow> _flows = new();
    private readonly Dictionary<IPAddress, RemoteHost> _hosts = new();
    private readonly Dictionary<string, AppInfo> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IPAddress, (string host, GeoInfo geo, AsnInfo asn)> _presets = new();
    private long _ver, _flowId;

    // Exclusion list. _exNamed: addresses excluded because their name matched a host rule (with that name).
    // _gone: hosts and apps taken out of the live session, so clients can drop them; a client that asks for
    // changes from before _goneFloor gets a fresh snapshot instead.
    private ExclusionSet _ex = ExclusionSet.Empty;
    private readonly Dictionary<IPAddress, string> _exNamed = new();
    private readonly List<(long ver, bool host, string key)> _gone = new();
    private long _goneFloor;
    // Company and country rules: addresses dropped because their owner or location matched (with what they had).
    private readonly Dictionary<IPAddress, (string? cc, string? org)> _exGeo = new();
    // Watch list: companies and countries the user wants to hear about.
    private ExclusionSet _watch = ExclusionSet.Empty;
    private static readonly TimeSpan ThreatCooldown = TimeSpan.FromHours(24);

    // Live throughput series (one point per second, last hour).
    private const int SeriesLen = 3600;
    private readonly long[] _seriesT = new long[SeriesLen];
    private readonly double[] _seriesUp = new double[SeriesLen], _seriesDown = new double[SeriesLen];
    private int _seriesHead, _seriesCount;
    private long _secSent, _secRecv, _totalSent, _totalRecv;
    private double _rateUp, _rateDown;
    private long _ifaceUp = -1, _ifaceDown = -1;   // polling mode: adapter counters for the last second

    // History deltas waiting to be flushed.
    private Dictionary<(long minute, string app, string ip, int port, Proto proto), long[]> _pending = new();
    private Dictionary<(long hour, string net), long[]> _pendingNet = new();

    /// <summary>Names the network a connection goes over (demo mode supplies its own); by default <see cref="NetworkInfo.KeyFor"/>.</summary>
    public Func<IPAddress, IPAddress, string>? NetResolver { get; set; }

    // Monthly data usage, worked out once a minute off the capture thread.
    private object? _usage;
    private long _usageVer;
    private DateTime _lastUsage = DateTime.MinValue, _lastGeoCheck = DateTime.UtcNow.AddHours(-12).AddMinutes(3);

    // Alerts
    private readonly List<AlertItem> _alerts = new();
    private readonly HashSet<string> _knownApps, _knownCountries;
    private readonly Dictionary<string, DateTime> _alertCooldown = new();
    private readonly DateTime _learningUntil;
    public event Action<AlertItem>? AlertRaised;

    private readonly Channel<RemoteHost> _hostQueue = Channel.CreateUnbounded<RemoteHost>();
    private readonly Channel<AppInfo> _appQueue = Channel.CreateUnbounded<AppInfo>();
    private readonly System.Threading.Timer _tick, _flush;
    private DateTime _lastPrune = DateTime.MinValue;

    public string Mode { get; set; } = "starting";       // etw | polling | demo
    public string? ModeDetail { get; set; }
    public bool Elevated { get; set; }
    public bool Demo { get; }
    public bool Paused { get; set; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;

    public TrafficEngine(AppSettings settings, GeoIpService geo, bool demo)
    {
        Settings = settings;
        Geo = geo;
        Demo = demo;
        Names = new HostnameResolver { ReverseEnabled = settings.ReverseDns && !demo };
        Procs = new ProcessResolver();
        Sigs = new SignatureChecker();
        DbPath = AppPaths.HistoryDb(demo);
        Store = new HistoryStore(DbPath);
        _ex = new ExclusionSet(settings.Exclusions);
        _watch = new ExclusionSet(settings.Watch);
        Threats = new ThreatLists(settings, demo);
        _knownApps = Store.KnownApps();
        _knownCountries = Store.KnownCountries();
        _learningUntil = _knownApps.Count == 0 ? DateTime.UtcNow.AddMinutes(10) : DateTime.MinValue;
        _alerts.AddRange(Store.GetAlerts(0, long.MaxValue, 300).OrderBy(a => a.Id));
        // Re-arm cooldowns from stored alerts, so restarting doesn't repeat warnings the user has already seen.
        foreach (var a in _alerts)
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(a.Time).UtcDateTime;
            var (key, span) = a.Kind switch
            {
                "unsigned" when a.App != null => ("unsigned:" + a.App, UnsignedCooldown),
                "upload" when a.App != null => ("upload:" + a.App, TimeSpan.FromMinutes(10)),
                "threat" when a.Ip != null => ("threat:" + a.Ip, ThreatCooldown),
                _ => ((string?)null, TimeSpan.Zero),
            };
            if (key != null && at + span > DateTime.UtcNow) _alertCooldown[key] = at + span;
        }

        Names.NameLearned += OnNameLearned;
        Sigs.Checked += OnSignatureChecked;
        Geo.Reloaded += () => { lock (_gate) foreach (var h in _hosts.Values) h.Enriched = false; foreach (var h in SnapshotHosts()) _hostQueue.Writer.TryWrite(h); };
        Threats.Updated += RecheckThreats;

        _ = Task.Run(HostEnrichLoop);
        _ = Task.Run(AppEnrichLoop);
        _tick = new System.Threading.Timer(_ => SafeTick(), null, 1000, 1000);
        _flush = new System.Threading.Timer(_ => Flush(), null, 5000, 5000);
    }

    private List<RemoteHost> SnapshotHosts() { lock (_gate) return _hosts.Values.ToList(); }

    // ------------------------------------------------------------------ capture input

    public void PresetHost(IPAddress ip, string host, GeoInfo geo, AsnInfo asn) { lock (_gate) _presets[ip] = (host, geo, asn); }

    public void OnTraffic(int pid, Proto proto, IPAddress local, int lport, IPAddress remote, int rport, int bytes, bool send)
        => OnTraffic(Procs.Resolve(pid), proto, local, lport, remote, rport, bytes, send);

    public void OnTraffic(ProcInfo proc, Proto proto, IPAddress local, int lport, IPAddress remote, int rport, int bytes, bool send)
    {
        if (Paused || bytes < 0) return;
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var f = GetFlow(proc, proto, local, lport, remote, rport, now, out _);
            if (f == null) return;
            f.Last = now; f.Host.Last = now;
            if (f.Closed && proto == Proto.Udp) f.Closed = false;
            var app = _apps[f.App];
            app.Last = now;
            if (send)
            {
                f.Sent += bytes; f.SecSent += bytes; f.Host.Sent += bytes; f.Host.SecSent += bytes;
                app.Sent += bytes; app.SecSent += bytes; _secSent += bytes; _totalSent += bytes;
            }
            else
            {
                f.Recv += bytes; f.SecRecv += bytes; f.Host.Recv += bytes; f.Host.SecRecv += bytes;
                app.Recv += bytes; app.SecRecv += bytes; _secRecv += bytes; _totalRecv += bytes;
            }
            var d = PendingFor(now, f);
            if (send) d[0] += bytes; else d[1] += bytes;
            if (f.Host.Kind != AddrKind.Loopback)
            {
                // Adapters can appear after the connection does (a VPN coming up, an address arriving late): look again.
                if (f.Net == NetworkInfo.Unknown && NetResolver == null) f.Net = NetworkInfo.KeyFor(f.Key.Local);
                var k = (new DateTimeOffset(now, TimeSpan.Zero).ToUnixTimeSeconds() / 3600, f.Net);
                if (!_pendingNet.TryGetValue(k, out var n)) _pendingNet[k] = n = new long[2];
                if (send) n[0] += bytes; else n[1] += bytes;
            }
        }
    }

    public void OnConnect(int pid, IPAddress local, int lport, IPAddress remote, int rport, bool inbound)
        => OnConnect(Procs.Resolve(pid), local, lport, remote, rport, inbound);

    public void OnConnect(ProcInfo proc, IPAddress local, int lport, IPAddress remote, int rport, bool inbound)
    {
        if (Paused) return;
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var f = GetFlow(proc, Proto.Tcp, local, lport, remote, rport, now, out bool created);
            if (f == null) return;
            f.Closed = false;
            f.TcpState = "Established";
            if (created || inbound) f.Inbound |= inbound;
            if (inbound) CheckInbound(f);
        }
    }

    public void OnDisconnect(int pid, IPAddress local, int lport, IPAddress remote, int rport)
    {
        var key = MakeKey(pid, Proto.Tcp, local, lport, remote, rport);
        lock (_gate)
        {
            if (_flows.TryGetValue(key, out var f) && !f.Closed)
            {
                f.Closed = true; f.ClosedAt = DateTime.UtcNow; f.TcpState = "Closed";
            }
        }
    }

    public void OnRetransmit(int pid, IPAddress local, int lport, IPAddress remote, int rport)
    {
        var key = MakeKey(pid, Proto.Tcp, local, lport, remote, rport);
        lock (_gate) if (_flows.TryGetValue(key, out var f)) f.Retransmits++;
    }

    /// <summary>Total adapter throughput for the last second (limited mode, where per-flow bytes are unknown).</summary>
    public void SetInterfaceRates(long up, long down)
    {
        lock (_gate) { _ifaceUp = up; _ifaceDown = down; }
    }

    /// <summary>Reconciles flows with the OS TCP table: discovers connections and their state, closes vanished ones.</summary>
    public void SyncTcpTable(List<NativeMethods.TcpRow> rows, bool touchLastSeen)
    {
        if (Paused) return;
        var listening = new HashSet<int>(rows.Where(r => r.State == 2).Select(r => r.LocalPort));
        var procs = new Dictionary<int, ProcInfo>();
        foreach (var r in rows) if (!procs.ContainsKey(r.Pid)) procs[r.Pid] = Procs.Resolve(r.Pid);
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var seen = new HashSet<FlowKey>();
            foreach (var r in rows)
            {
                if (r.State == 2 || r.Remote.Equals(IPAddress.Any) || r.Remote.Equals(IPAddress.IPv6Any)) continue;
                bool closing = r.State is 1 or 11 or 12;
                var key = MakeKey(r.Pid, Proto.Tcp, r.Local, r.LocalPort, r.Remote, r.RemotePort);
                if (closing && !_flows.ContainsKey(key)) continue;   // don't create flows for TIME_WAIT leftovers
                var f = GetFlow(procs[r.Pid], Proto.Tcp, r.Local, r.LocalPort, r.Remote, r.RemotePort, now, out bool created);
                if (f == null) continue;
                f.TcpState = NativeMethods.TcpStateName(r.State);
                if (created)
                {
                    f.Inbound = listening.Contains(r.LocalPort) && r.LocalPort < 49152;
                    if (f.Inbound) CheckInbound(f);
                }
                if (closing) { if (!f.Closed) { f.Closed = true; f.ClosedAt = now; } }
                else
                {
                    f.Closed = false;
                    if (touchLastSeen) { f.Last = now; f.Host.Last = now; _apps[f.App].Last = now; }
                }
                seen.Add(f.Key);
            }
            foreach (var f in _flows.Values)
                if (f.Key.Proto == Proto.Tcp && !f.Closed && !seen.Contains(f.Key) && (now - f.First).TotalSeconds > 2)
                { f.Closed = true; f.ClosedAt = now; f.TcpState = "Closed"; }
        }
    }

    private static FlowKey MakeKey(int pid, Proto proto, IPAddress local, int lport, IPAddress remote, int rport)
        => new(pid, proto, NetUtil.Normalize(local), lport, NetUtil.Normalize(remote), rport);

    private Flow? GetFlow(ProcInfo proc, Proto proto, IPAddress local, int lport, IPAddress remote, int rport, DateTime now, out bool created)
    {
        created = false;
        var key = MakeKey(proc.Pid, proto, local, lport, remote, rport);
        if (_flows.TryGetValue(key, out var f)) return f;

        var kind = NetUtil.Classify(key.Remote);
        if (kind == AddrKind.Unspecified) return null;
        if (kind == AddrKind.Loopback && Settings.HideLoopback) return null;
        if (_ex.Any && IsExcluded(proc.AppKey, key.Remote)) return null;

        if (!_hosts.TryGetValue(key.Remote, out var host))
        {
            host = new RemoteHost { Ip = key.Remote, IpStr = key.Remote.ToString(), Kind = kind, First = now, Last = now };
            var (cat, label) = Classifier.Categorize(null, null, kind);
            host.Category = cat; host.Service = label;
            host.Host = Names.Forward(key.Remote);
            if (host.Host != null) host.HostSource = "dns";
            host.Ver = ++_ver;
            _hosts[key.Remote] = host;
            _hostQueue.Writer.TryWrite(host);
            if (_hosts.Count > 20000) PruneHosts(now);
        }
        if (!_apps.TryGetValue(proc.AppKey, out var app))
        {
            app = new AppInfo
            {
                Key = proc.AppKey, Name = proc.Name, Path = proc.Path, Services = proc.Services, First = now, Last = now,
                FirstEverSeen = !_knownApps.Contains(proc.AppKey),
            };
            app.Ver = ++_ver;
            _apps[proc.AppKey] = app;
            _appQueue.Writer.TryWrite(app);
        }
        app.Pids.Add(proc.Pid);
        if (app.Path == null && proc.Path != null) { app.Path = proc.Path; _appQueue.Writer.TryWrite(app); }

        f = new Flow
        {
            Id = ++_flowId, Key = key, App = proc.AppKey, Host = host, First = now, Last = now,
            TcpState = proto == Proto.Tcp ? "Established" : null,
            Net = NetResolver?.Invoke(key.Local, key.Remote) ?? NetworkInfo.KeyFor(key.Local),
        };
        _flows[key] = f;
        created = true;
        host.Conns++;
        host.Apps.Add(proc.AppKey);
        host.Ports.Add(rport);
        host.Protos.Add(proto);
        host.Ver = ++_ver;
        app.Conns++;
        app.Hosts.Add(host.IpStr);
        if (host.Geo?.CountryCode != null) app.Countries.Add(host.Geo.CountryCode);
        app.Ver = ++_ver;
        PendingFor(now, f)[2] += 1;
        if (_flows.Count > 30000) PruneFlows(now, aggressive: true);
        return f;
    }

    // ------------------------------------------------------------------ exclusion list

    /// <summary>The current exclusion list (reports read it to leave excluded history out).</summary>
    public ExclusionSet Exclusions => _ex;

    /// <summary>Whether new traffic from this app to this address is ignored. Call under the lock.</summary>
    private bool IsExcluded(string appKey, IPAddress remote)
    {
        if (_ex.App(appKey) || _ex.Ip(remote) || _exNamed.ContainsKey(remote) || _exGeo.ContainsKey(remote)) return true;
        if (_hosts.ContainsKey(remote)) return false;   // a known host was checked when it got its name and location
        bool preset = _presets.TryGetValue(remote, out var p);
        if (_ex.HasHosts)
        {
            var name = preset ? p.host : Names.Forward(remote);
            if (_ex.Host(name))
            {
                if (_exNamed.Count > 50000) _exNamed.Clear();
                _exNamed[remote] = name!;
                return true;
            }
        }
        if (_ex.HasGeo && NetUtil.Classify(remote) == AddrKind.Public)
        {
            var (cc, org) = preset ? (p.geo.CountryCode, p.asn.Org) : (Geo.LookupCity(remote)?.CountryCode, Geo.LookupAsn(remote)?.Org);
            if (_ex.GeoMatch(cc, org) != null)
            {
                if (_exGeo.Count > 50000) _exGeo.Clear();
                _exGeo[remote] = (cc, org);
                return true;
            }
        }
        return false;
    }

    /// <summary>Replaces the exclusion list and takes everything it now covers out of the live session.</summary>
    public void SetExclusions(IEnumerable<ExclusionRule> rules)
    {
        lock (_gate)
        {
            _ex = new ExclusionSet(rules);
            foreach (var ip in _exNamed.Where(kv => !_ex.Host(kv.Value)).Select(kv => kv.Key).ToList()) _exNamed.Remove(ip);
            foreach (var ip in _exGeo.Where(kv => _ex.GeoMatch(kv.Value.cc, kv.Value.org) == null).Select(kv => kv.Key).ToList()) _exGeo.Remove(ip);
            Purge();
        }
    }

    /// <summary>
    /// Removes excluded hosts, apps and connections from the live session (under the lock). A server whose only apps
    /// are excluded goes too, and so does an app whose only servers are. Byte counts of what stays are reduced by
    /// what it exchanged with what went, and the session totals become the sum of the remaining apps.
    /// </summary>
    private void Purge()
    {
        if (!_ex.Any) return;
        var deadApps = new HashSet<string>(_apps.Keys.Where(_ex.App), StringComparer.OrdinalIgnoreCase);
        var deadHosts = new Dictionary<string, RemoteHost>();
        foreach (var h in _hosts.Values)
        {
            if (h.Host != null && _ex.Host(h.Host)) _exNamed[h.Ip] = h.Host;
            if (_ex.HasGeo && _ex.GeoMatch(h.Geo?.CountryCode, h.Asn?.Org) != null) _exGeo[h.Ip] = (h.Geo?.CountryCode, h.Asn?.Org);
            if (_ex.Ip(h.Ip) || _exNamed.ContainsKey(h.Ip) || _exGeo.ContainsKey(h.Ip) || (h.Apps.Count > 0 && h.Apps.All(deadApps.Contains)))
                deadHosts[h.IpStr] = h;
        }
        foreach (var a in _apps.Values)
            if (!deadApps.Contains(a.Key) && a.Hosts.Count > 0 && a.Hosts.All(deadHosts.ContainsKey)) deadApps.Add(a.Key);
        if (deadApps.Count == 0 && deadHosts.Count == 0) return;

        // What surviving apps exchanged with removed servers. A server used by one app only gives the exact figure;
        // otherwise count the connections still held (older closed ones have been pruned).
        var exact = new HashSet<string>();
        foreach (var h in deadHosts.Values)
        {
            if (h.Apps.Count == 1 && _apps.TryGetValue(h.Apps.First(), out var only) && !deadApps.Contains(only.Key))
            {
                only.Sent = Math.Max(0, only.Sent - h.Sent); only.Recv = Math.Max(0, only.Recv - h.Recv);
                exact.Add(h.IpStr);
            }
            foreach (var ak in h.Apps)
                if (_apps.TryGetValue(ak, out var a)) { a.Hosts.Remove(h.IpStr); a.Ver = ++_ver; }
        }
        foreach (var f in _flows.Values.Where(f => deadHosts.ContainsKey(f.Host.IpStr) || deadApps.Contains(f.App)).ToList())
        {
            _flows.Remove(f.Key);
            bool hostGone = deadHosts.ContainsKey(f.Host.IpStr), appGone = deadApps.Contains(f.App);
            if (!hostGone)
            {
                var h = f.Host;
                h.Sent = Math.Max(0, h.Sent - f.Sent); h.Recv = Math.Max(0, h.Recv - f.Recv); h.Conns = Math.Max(0, h.Conns - 1);
                h.Ver = ++_ver;
            }
            if (!appGone && _apps.TryGetValue(f.App, out var a))
            {
                if (!exact.Contains(f.Host.IpStr)) { a.Sent = Math.Max(0, a.Sent - f.Sent); a.Recv = Math.Max(0, a.Recv - f.Recv); }
                a.Conns = Math.Max(0, a.Conns - 1);
                a.Ver = ++_ver;
            }
        }
        foreach (var h in _hosts.Values)
            if (!deadHosts.ContainsKey(h.IpStr) && h.Apps.RemoveWhere(deadApps.Contains) > 0) h.Ver = ++_ver;
        foreach (var h in deadHosts.Values) { _hosts.Remove(h.Ip); Gone(true, h.IpStr); }
        foreach (var k in deadApps) { _apps.Remove(k); Gone(false, k); }

        _totalSent = _apps.Values.Sum(a => a.Sent);
        _totalRecv = _apps.Values.Sum(a => a.Recv);
        // Not-yet-written history for what was excluded is dropped, so it never reaches the database.
        _pending = _pending.Where(kv => !deadApps.Contains(kv.Key.app) && !deadHosts.ContainsKey(kv.Key.ip) && !_ex.Ip(kv.Key.ip))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        _ver++;
    }

    private void Gone(bool host, string key)
    {
        _gone.Add((++_ver, host, key));
        if (_gone.Count > 5000)
        {
            _goneFloor = _gone[999].ver;
            _gone.RemoveRange(0, 1000);
        }
    }

    /// <summary>A host just got a name (DNS, reverse lookup or demo data): drop it if a host rule covers that name.</summary>
    private bool DropIfNameExcluded(RemoteHost h)
    {
        if (!_ex.HasHosts || h.Host == null || !_ex.Host(h.Host) || !_hosts.ContainsKey(h.Ip)) return false;
        _exNamed[h.Ip] = h.Host;
        Purge();
        return true;
    }

    /// <summary>A host just got its location and owner: drop it if a company or country rule covers them.</summary>
    private bool DropIfGeoExcluded(RemoteHost h)
    {
        if (!_ex.HasGeo || !_hosts.ContainsKey(h.Ip) || _ex.GeoMatch(h.Geo?.CountryCode, h.Asn?.Org) == null) return false;
        _exGeo[h.Ip] = (h.Geo?.CountryCode, h.Asn?.Org);
        Purge();
        return true;
    }

    // ------------------------------------------------------------------ threat lists and watch list

    private string AppNames(RemoteHost h) =>
        h.Apps.Count == 0 ? "An app" : string.Join(", ", h.Apps.Take(3).Select(k => _apps.TryGetValue(k, out var a) ? a.Description ?? a.Name : k));

    private static string Place(RemoteHost h)
    {
        var bits = new List<string>();
        if (h.Asn?.Org is { Length: > 0 } o) bits.Add(Classifier.PrettyOrg(o));
        if (h.Geo?.Country is { Length: > 0 } c) bits.Add(h.Geo.City is { Length: > 0 } city ? $"{city}, {c}" : c);
        return bits.Count > 0 ? $" ({string.Join(", ", bits)})" : "";
    }

    /// <summary>Checks a host against the threat lists (under the lock). Returns an alert when it is newly listed.</summary>
    private AlertItem? CheckThreat(RemoteHost h)
    {
        var list = Threats.Enabled && h.Kind == AddrKind.Public ? Threats.Match(h.Ip, h.Host) : null;
        if (list == h.Threat) return null;
        h.Threat = list; h.Ver = ++_ver;
        if (list == null) return null;
        return new AlertItem
        {
            Kind = "threat", Severity = "critical",
            Title = $"Connection to a server on a blocklist: {h.Host ?? h.IpStr}",
            Detail = $"{AppNames(h)} connected to {h.Host ?? h.IpStr}{Place(h)}, which is on {list}. Lists like this name servers " +
                     "used for spam, malware or attacks. If you don't recognise the app, consider blocking it.",
            App = h.Apps.FirstOrDefault(), Ip = h.IpStr,
        };
    }

    /// <summary>Checks every server in the session again, after a list was downloaded or the lists were turned on or off.</summary>
    public void RecheckThreats()
    {
        var alerts = new List<AlertItem>();
        lock (_gate) foreach (var h in _hosts.Values) if (CheckThreat(h) is { } a) alerts.Add(a);
        foreach (var a in alerts.Take(20)) Raise(a, "threat:" + a.Ip, ThreatCooldown);
    }

    /// <summary>A watched company or country (under the lock): the alert and its cooldown key, or null.</summary>
    private (AlertItem alert, string key)? CheckWatch(RemoteHost h)
    {
        if (!_watch.HasGeo || h.Kind != AddrKind.Public || _watch.GeoMatch(h.Geo?.CountryCode, h.Asn?.Org) is not { } m) return null;
        bool country = m.kind == "country";
        var what = country ? h.Geo?.Country ?? m.value : Classifier.PrettyOrg(h.Asn?.Org ?? m.value);
        var app = h.Apps.FirstOrDefault();
        return (new AlertItem
        {
            Kind = "watch", Severity = "warning",
            Title = $"Connection to {what}",
            Detail = $"{AppNames(h)} connected to {h.Host ?? h.IpStr}{Place(h)}. You asked to be told about connections to " +
                     (country ? "this country." : "this company."),
            App = app, Ip = h.IpStr,
        }, $"watch:{m.kind}:{m.value}:{app}");
    }

    /// <summary>Replaces the watch list, and reports watched servers already connected.</summary>
    public void SetWatch(IEnumerable<ExclusionRule> rules)
    {
        var alerts = new List<(AlertItem, string)>();
        lock (_gate)
        {
            _watch = new ExclusionSet(rules);
            foreach (var h in _hosts.Values) if (h.ActiveConns > 0 && CheckWatch(h) is { } w) alerts.Add(w);
        }
        foreach (var (a, k) in alerts.Take(10)) Raise(a, k, TimeSpan.FromHours(1));
    }

    private long[] PendingFor(DateTime now, Flow f)
    {
        long minute = new DateTimeOffset(now, TimeSpan.Zero).ToUnixTimeSeconds() / 60;
        var k = (minute, f.App, f.Host.IpStr, f.Key.RemotePort, f.Key.Proto);
        if (!_pending.TryGetValue(k, out var d)) _pending[k] = d = new long[3];
        return d;
    }

    // ------------------------------------------------------------------ enrichment

    private async Task HostEnrichLoop()
    {
        await foreach (var h in _hostQueue.Reader.ReadAllAsync())
        {
            try { await EnrichHost(h); }
            catch (Exception ex) { Log.Error("Enrich host failed", ex); }
        }
    }

    private async Task EnrichHost(RemoteHost h)
    {
        if (h.Enriched) return;
        GeoInfo? geo = null; AsnInfo? asn = null; string? presetHost = null;
        lock (_gate)
        {
            if (_presets.TryGetValue(h.Ip, out var p)) { geo = p.geo; asn = p.asn; presetHost = p.host; }
        }
        if (geo == null && h.Kind == AddrKind.Public)
        {
            geo = Geo.LookupCity(h.Ip);
            asn = Geo.LookupAsn(h.Ip);
        }
        string? ptr = null;
        if (presetHost == null && h.Host == null && h.Kind is AddrKind.Public or AddrKind.Private or AddrKind.LinkLocal)
            ptr = await Names.ReverseAsync(h.Ip);

        AlertItem? countryAlert = null, threatAlert = null;
        (AlertItem alert, string key)? watchAlert = null;
        string? newCountry = null;
        lock (_gate)
        {
            h.Geo = geo ?? h.Geo;
            h.Asn = asn ?? h.Asn;
            if (presetHost != null) { h.Host = presetHost; h.HostSource = "demo"; }
            else if (h.Host == null && ptr != null) { h.Host = ptr; h.HostSource = "ptr"; }
            h.Enriched = true;
            if (DropIfNameExcluded(h) || DropIfGeoExcluded(h)) return;
            threatAlert = CheckThreat(h);
            watchAlert = CheckWatch(h);
            var (cat, label) = Classifier.Categorize(h.Host, h.Asn?.Org, h.Kind);
            h.Category = cat; h.Service = label;
            h.Dirty = true; h.Ver = ++_ver;
            var cc = h.Geo?.CountryCode;
            if (cc != null)
            {
                foreach (var a in h.Apps) if (_apps.TryGetValue(a, out var app)) { app.Countries.Add(cc); app.Ver = ++_ver; }
                if (_knownCountries.Add(cc))
                {
                    newCountry = cc;
                    if (Settings.AlertNewCountries && DateTime.UtcNow > _learningUntil)
                        countryAlert = new AlertItem
                        {
                            Kind = "new-country", Severity = "info",
                            Title = $"First connection to {h.Geo!.Country ?? cc}",
                            Detail = $"{string.Join(", ", h.Apps.Take(3))} connected to {h.Host ?? h.IpStr}" +
                                     (h.Asn?.Org != null ? $" ({h.Asn.Org})" : "") + (h.Geo.City != null ? $" in {h.Geo.City}" : "") + ".",
                            App = h.Apps.FirstOrDefault(), Ip = h.IpStr,
                        };
                }
            }
        }
        if (newCountry != null)
        {
            try { Store.MarkCountry(newCountry, NetUtil.NowMs()); } catch (Exception ex) { Log.Error("MarkCountry failed", ex); }
        }
        if (countryAlert != null) Raise(countryAlert, null);
        if (threatAlert != null) Raise(threatAlert, "threat:" + threatAlert.Ip, ThreatCooldown);
        if (watchAlert is { } w) Raise(w.alert, w.key, TimeSpan.FromHours(1));
    }

    private void OnNameLearned(IPAddress ip, string name)
    {
        AlertItem? threat;
        lock (_gate)
        {
            if (!_hosts.TryGetValue(ip, out var h) || h.HostSource == "dns" && h.Host == name) return;
            h.Host = name; h.HostSource = "dns";
            if (DropIfNameExcluded(h)) return;
            var (cat, label) = Classifier.Categorize(h.Host, h.Asn?.Org, h.Kind);
            h.Category = cat; h.Service = label;
            h.Dirty = true; h.Ver = ++_ver;
            threat = h.Enriched ? CheckThreat(h) : null;
        }
        if (threat != null) Raise(threat, "threat:" + threat.Ip, ThreatCooldown);
    }

    private async Task AppEnrichLoop()
    {
        await foreach (var app in _appQueue.Reader.ReadAllAsync())
        {
            try
            {
                var (desc, company) = Demo ? (null, null) : ProcessResolver.FileMeta(app.Path);
                bool newApp;
                string? presetSig = null;
                lock (_gate)
                {
                    if (_appPresets.TryGetValue(app.Key, out var pre))
                    {
                        app.Description = pre.desc; app.Company = pre.company; app.Publisher = pre.publisher;
                        app.Signature = presetSig = pre.sig;
                    }
                    app.Description ??= desc ?? app.Services;
                    app.Company ??= company;
                    if (app.Key == "System") app.Description ??= "Windows kernel (file sharing, network services)";
                    app.Dirty = true; app.Ver = ++_ver;
                    newApp = app.FirstEverSeen;
                    app.FirstEverSeen = false;
                    _knownApps.Add(app.Key);
                }
                if (!Demo) Sigs.Enqueue(app.Path);
                else if (presetSig is "unsigned" or "invalid") MaybeAlertUnsigned(app, presetSig);
                if (newApp && Settings.AlertNewApps && DateTime.UtcNow > _learningUntil)
                    Raise(new AlertItem
                    {
                        Kind = "new-app", Severity = "info",
                        Title = $"{app.Description ?? app.Name} went online for the first time",
                        Detail = app.Path != null ? $"{app.Path}" : app.Key,
                        App = app.Key,
                    }, null);
            }
            catch (Exception ex) { Log.Error("Enrich app failed", ex); }
        }
    }

    private void OnSignatureChecked(string path, SignatureChecker.Result r)
    {
        var flagged = new List<AppInfo>();
        lock (_gate)
        {
            foreach (var a in _apps.Values)
            {
                if (!string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)) continue;
                a.Signature = r.Status; a.Publisher = r.Publisher; a.Dirty = true; a.Ver = ++_ver;
                if (r.Status is "unsigned" or "invalid") flagged.Add(a);
            }
        }
        foreach (var a in flagged) MaybeAlertUnsigned(a, r.Status);
    }

    private static readonly TimeSpan UnsignedCooldown = TimeSpan.FromDays(7);

    private void MaybeAlertUnsigned(AppInfo a, string status)
    {
        if (!Settings.AlertUnsigned) return;
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (a.Path != null && a.Path.StartsWith(win, StringComparison.OrdinalIgnoreCase) && status == "unsigned") return;
        Raise(new AlertItem
        {
            Kind = "unsigned", Severity = status == "invalid" ? "serious" : "warning",
            Title = status == "invalid" ? $"{a.Name} has an invalid digital signature" : $"Unsigned app is using the internet: {a.Name}",
            Detail = $"{a.Path} — its publisher can't be verified. If you don't recognise it, consider blocking it.",
            App = a.Key,
        }, "unsigned:" + a.Key, UnsignedCooldown);
    }

    private readonly Dictionary<string, (string desc, string company, string? publisher, string sig)> _appPresets = new(StringComparer.OrdinalIgnoreCase);

    public void PresetApp(string key, string desc, string company, string? publisher, string sig)
    {
        lock (_gate) _appPresets[key] = (desc, company, publisher, sig);
    }

    private void CheckInbound(Flow f)
    {
        f.Host.InboundSeen = true;
        f.Host.Ver = ++_ver;
        if (!Settings.AlertInbound || f.Host.Kind != AddrKind.Public) return;
        var a = new AlertItem
        {
            Kind = "inbound", Severity = "warning",
            Title = $"Inbound connection from the internet to {f.App}",
            Detail = $"{f.Host.IpStr} connected to local port {f.Key.LocalPort} ({Classifier.ServiceName(f.Key.Proto, f.Key.LocalPort)}).",
            App = f.App, Ip = f.Host.IpStr,
        };
        // Raise outside the lock to avoid DB work under it.
        ThreadPool.QueueUserWorkItem(_ => Raise(a, $"inbound:{f.App}:{f.Key.LocalPort}", TimeSpan.FromMinutes(30)));
    }

    public void Raise(AlertItem a, string? cooldownKey, TimeSpan? cooldown = null)
    {
        lock (_gate)
        {
            if (cooldownKey != null)
            {
                if (_alertCooldown.TryGetValue(cooldownKey, out var until) && until > DateTime.UtcNow) return;
                _alertCooldown[cooldownKey] = DateTime.UtcNow + (cooldown ?? TimeSpan.FromMinutes(10));
            }
        }
        a.Time = NetUtil.NowMs();
        try { a.Id = Store.AddAlert(a); } catch (Exception ex) { Log.Error("Store alert failed", ex); }
        lock (_gate)
        {
            _alerts.Add(a);
            if (_alerts.Count > 500) _alerts.RemoveRange(0, _alerts.Count - 500);
        }
        try { AlertRaised?.Invoke(a); } catch { }
    }

    // ------------------------------------------------------------------ per-second tick

    private void SafeTick()
    {
        try { Tick(); } catch (Exception ex) { Log.Error("Tick failed", ex); }
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        var uploadAlerts = new List<AlertItem>();
        lock (_gate)
        {
            double up = _secSent, down = _secRecv;
            if (Mode == "polling" && _ifaceUp >= 0) { up = _ifaceUp; down = _ifaceDown; }
            _rateUp = up; _rateDown = down;
            _secSent = _secRecv = 0;
            _seriesT[_seriesHead] = NetUtil.UnixMs(now) / 1000 * 1000;
            _seriesUp[_seriesHead] = up; _seriesDown[_seriesHead] = down;
            _seriesHead = (_seriesHead + 1) % SeriesLen;
            _seriesCount = Math.Min(SeriesLen, _seriesCount + 1);

            foreach (var h in _hosts.Values) h.ActiveConns = 0;
            foreach (var a in _apps.Values) a.ActiveConns = 0;
            foreach (var f in _flows.Values)
            {
                f.RateUp = f.SecSent; f.RateDown = f.SecRecv; f.SecSent = f.SecRecv = 0;
                if (!f.Closed && f.Key.Proto == Proto.Udp && (now - f.Last).TotalSeconds > 60)
                { f.Closed = true; f.ClosedAt = now; }
                if (!f.Closed)
                {
                    f.Host.ActiveConns++;
                    if (_apps.TryGetValue(f.App, out var a)) a.ActiveConns++;
                }
            }
            foreach (var h in _hosts.Values)
            {
                bool changed = h.RateUp != h.SecSent || h.RateDown != h.SecRecv;
                h.RateUp = h.SecSent; h.RateDown = h.SecRecv; h.SecSent = h.SecRecv = 0;
                h.Spark.Push((float)(h.RateUp + h.RateDown));
                if (changed) h.Ver = ++_ver;
            }
            long thresh = (long)Settings.UploadAlertMbPerMin * 1024 * 1024;
            foreach (var a in _apps.Values)
            {
                bool changed = a.RateUp != a.SecSent || a.RateDown != a.SecRecv;
                a.RateUp = a.SecSent; a.RateDown = a.SecRecv;
                if (a.SecSent > 0) a.UploadWindow.Enqueue((now, a.SecSent));
                a.SecSent = a.SecRecv = 0;
                while (a.UploadWindow.Count > 0 && (now - a.UploadWindow.Peek().t).TotalSeconds > 60) a.UploadWindow.Dequeue();
                a.Spark.Push((float)(a.RateUp + a.RateDown));
                if (changed) a.Ver = ++_ver;
                if (thresh > 0 && a.UploadWindow.Count > 0)
                {
                    long sum = 0; foreach (var (_, s) in a.UploadWindow) sum += s;
                    if (sum >= thresh)
                    {
                        var top = _flows.Values.Where(f => f.App == a.Key).OrderByDescending(f => f.Sent).FirstOrDefault();
                        uploadAlerts.Add(new AlertItem
                        {
                            Kind = "upload", Severity = "warning",
                            Title = $"{a.Description ?? a.Name} uploaded {Fmt.Bytes(sum)} in the last minute",
                            Detail = top != null ? $"Mostly to {top.Host.Host ?? top.Host.IpStr}" +
                                (top.Host.Geo?.Country != null ? $" ({top.Host.Geo.Country})" : "") + "." : "",
                            App = a.Key, Ip = top?.Host.IpStr,
                        });
                    }
                }
            }
            if ((now - _lastPruneFlows).TotalSeconds > 30) { PruneFlows(now, false); _lastPruneFlows = now; }
        }
        foreach (var a in uploadAlerts) Raise(a, "upload:" + a.App, TimeSpan.FromMinutes(10));
        if ((now - _lastUsage).TotalSeconds >= 60)
        {
            _lastUsage = now;
            ThreadPool.QueueUserWorkItem(_ => UpdateUsage());
        }
        if ((now - _lastGeoCheck).TotalHours >= 12)
        {
            _lastGeoCheck = now;
            if (Settings.GeoAutoUpdate && !Demo) _ = Task.Run(AutoUpdateGeoAsync);
        }
        if ((now - _lastPrune).TotalHours > 6)
        {
            _lastPrune = now;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Store.Prune(Settings.MinuteRetentionDays, Settings.HourRetentionDays); }
                catch (Exception ex) { Log.Error("Prune failed", ex); }
            });
        }
    }

    private DateTime _lastPruneFlows = DateTime.MinValue;

    // ------------------------------------------------------------------ monthly usage, location database updates

    /// <summary>The billing month that contains <paramref name="now"/> (local time), starting on the given day.</summary>
    public static (DateTime start, DateTime end) UsageCycle(DateTime now, int day)
    {
        var start = new DateTime(now.Year, now.Month, Math.Clamp(day, 1, 28), 0, 0, 0, DateTimeKind.Local);
        if (now < start) start = start.AddMonths(-1);
        return (start, start.AddMonths(1));
    }

    /// <summary>
    /// Internet traffic (to and from public addresses) since the cycle started, with a projection for the whole
    /// cycle and alerts at 80 % and 100 % of the cap (each once a cycle). Sizes use 1 GB = 10^9 bytes, as providers count.
    /// </summary>
    /// <summary>The main app's paired PCs and their internet use this month (for the "all PCs" total and the allowance).</summary>
    public Func<List<(string name, long used, bool online)>?>? OtherUsage { get; set; }

    public void UpdateUsage()
    {
        try
        {
            var now = DateTime.Now;
            var (start, end) = UsageCycle(now, Settings.UsageCycleDay);
            long fromHour = new DateTimeOffset(start).ToUnixTimeSeconds() / 3600;
            var rows = Store.InternetByHour(fromHour);
            long sent = rows.Sum(r => r.sent), recv = rows.Sum(r => r.recv), used = sent + recv;
            var days = new SortedDictionary<DateTime, long>();
            for (var d = start; d < end; d = d.AddDays(1)) days[d] = 0;
            foreach (var r in rows)
            {
                var day = DateTimeOffset.FromUnixTimeSeconds(r.hour * 3600).LocalDateTime.Date;
                if (days.ContainsKey(day)) days[day] += r.sent + r.recv;
            }
            double cap = Math.Max(0, Settings.UsageCapGb) * 1e9;
            double elapsed = (now - start).TotalHours, total = (end - start).TotalHours;
            long ToMs(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();
            // With paired PCs the allowance covers them all (they share the internet connection).
            List<(string name, long used, bool online)>? others = null;
            try { others = OtherUsage?.Invoke(); } catch { }
            long all = used + (others?.Sum(o => o.used) ?? 0);
            var usage = new
            {
                used, sent, recv, cap = (long)cap, pct = cap > 0 ? all / cap * 100 : (double?)null,
                all, others = others?.Select(o => new { o.name, o.used, o.online }).ToList(),
                allProjected = others is { Count: > 0 } && elapsed >= 24 ? (long)(all / elapsed * total) : (long?)null,
                start = ToMs(start), end = ToMs(end), cycleDay = Settings.UsageCycleDay,
                projected = elapsed >= 24 ? (long)(used / elapsed * total) : (long?)null,
                daysLeft = Math.Max(0, (int)Math.Ceiling((end - now).TotalDays)),
                days = days.Select(kv => new[] { ToMs(kv.Key), kv.Value }).ToList(),
            };
            lock (_gate) { _usage = usage; _usageVer = ++_ver; }

            if (cap <= 0 || !Settings.AlertUsage) return;
            int level = all >= cap ? 100 : all >= cap * 0.8 ? 80 : 0;
            if (level == 0) return;
            string cycle = start.ToString("yyyy-MM-dd");
            var last = Store.GetMeta("usage_alert")?.Split(':');
            if (last is { Length: 2 } && last[0] == cycle && int.TryParse(last[1], out var lv) && lv >= level) return;
            Store.SetMeta("usage_alert", $"{cycle}:{level}");
            string capText = Settings.UsageCapGb >= 1000 ? $"{Settings.UsageCapGb / 1000:0.##} TB" : $"{Settings.UsageCapGb:0.##} GB";
            Raise(new AlertItem
            {
                Kind = "usage", Severity = level == 100 ? "serious" : "warning",
                Title = level == 100 ? $"You've used your {capText} monthly data allowance" : $"You've used 80% of your {capText} monthly data",
                Detail = $"{all / 1e9:0.#} GB used since {start:MMMM d}{(others is { Count: > 0 } ? $" by this PC and {others.Count} paired PC{(others.Count == 1 ? "" : "s")}" : "")}; the month resets on {end:MMMM d}." +
                         ((others is { Count: > 0 } ? usage.allProjected : usage.projected) is long pr && level < 100 ? $" At this rate you'll use about {pr / 1e9:0} GB." : ""),
            }, null);
        }
        catch (Exception ex) { Log.Error("Usage update failed", ex); }
    }

    /// <summary>With the user's permission (Settings → Location database), fetches the new monthly edition once it is out.</summary>
    private async Task AutoUpdateGeoAsync()
    {
        try
        {
            if (Geo.UpToDate || Geo.Status == "downloading") return;
            if (DateTime.UtcNow.Day < 2 && Geo.Edition != null) return;   // give DB-IP a day to publish the new month
            await Geo.DownloadAsync();
            if (Geo.LastResult == "installed")
                Raise(new AlertItem
                {
                    Kind = "update", Severity = "info", Title = "Location database updated",
                    Detail = $"Ready Network Watch downloaded the DB-IP {Geo.Edition} edition (you turned on automatic updates in Settings).",
                }, null);
        }
        catch (Exception ex) { Log.Error("Automatic location database update failed", ex); }
    }

    private void PruneFlows(DateTime now, bool aggressive)
    {
        var keep = TimeSpan.FromMinutes(aggressive ? 2 : 15);
        var dead = _flows.Values.Where(f => f.Closed && now - f.ClosedAt > keep).Select(f => f.Key).ToList();
        foreach (var k in dead) _flows.Remove(k);
    }

    private void PruneHosts(DateTime now)
    {
        var active = new HashSet<IPAddress>(_flows.Values.Select(f => f.Key.Remote));
        foreach (var h in _hosts.Values.Where(h => !active.Contains(h.Ip)).OrderBy(h => h.Last).Take(5000).ToList())
            _hosts.Remove(h.Ip);
    }

    // ------------------------------------------------------------------ persistence

    private int _flushing;

    public void Flush()
    {
        if (Interlocked.Exchange(ref _flushing, 1) == 1) return;
        try
        {
            Dictionary<(long, string, string, int, Proto), long[]> pending;
            Dictionary<(long hour, string net), long[]> pendingNet;
            var hosts = new List<HostRecord>();
            var apps = new List<AppRecord>();
            lock (_gate)
            {
                pending = _pending;
                _pending = new();
                pendingNet = _pendingNet;
                _pendingNet = new();
                foreach (var h in _hosts.Values)
                {
                    if (!h.Dirty) continue;
                    h.Dirty = false;
                    hosts.Add(new HostRecord
                    {
                        Ip = h.IpStr, Host = h.Host, Org = h.Asn?.Org, Asn = h.Asn?.Number ?? 0, Cc = h.Geo?.CountryCode,
                        Country = h.Geo?.Country, Region = h.Geo?.Region, City = h.Geo?.City, Lat = h.Geo?.Lat, Lon = h.Geo?.Lon,
                        Category = h.Category, Service = h.Service, Kind = NetUtil.KindName(h.Kind),
                        First = NetUtil.UnixMs(h.First), Last = NetUtil.UnixMs(h.Last),
                    });
                }
                foreach (var a in _apps.Values)
                {
                    if (!a.Dirty) continue;
                    a.Dirty = false;
                    apps.Add(new AppRecord
                    {
                        Key = a.Key, Name = a.Name, Path = a.Path, Description = a.Description, Company = a.Company,
                        Publisher = a.Publisher, Signature = a.Signature, First = NetUtil.UnixMs(a.First), Last = NetUtil.UnixMs(a.Last),
                    });
                }
            }
            var rows = pending.Select(kv => new TrafficRow(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Key.Item4,
                (int)kv.Key.Item5, kv.Value[0], kv.Value[1], (int)kv.Value[2])).ToList();
            // hosts must exist before reports join on them; apps likewise.
            Store.Write(rows, hosts, apps, pendingNet.Select(kv => (kv.Key.hour, kv.Key.net, kv.Value[0], kv.Value[1])).ToList());
        }
        catch (Exception ex) { Log.Error("Flush failed", ex); }
        finally { Interlocked.Exchange(ref _flushing, 0); }
    }

    // ------------------------------------------------------------------ read API (snapshots for the UI)

    public object Live(long sinceVer, long sinceSeriesT, long sinceAlertId)
    {
        lock (_gate)
        {
            // Too far behind to list what was removed (or the session was reset): send everything again.
            bool reset = sinceVer > 0 && sinceVer < _goneFloor;
            if (reset) { sinceVer = 0; sinceSeriesT = 0; }
            var gone = _gone.Where(g => sinceVer > 0 && g.ver > sinceVer).ToList();
            var hosts = _hosts.Values.Where(h => h.Ver > sinceVer).Select(HostDto).ToList();
            var apps = _apps.Values.Where(a => a.Ver > sinceVer).Select(AppDto).ToList();
            var series = new List<double[]>();
            for (int i = 0; i < _seriesCount; i++)
            {
                int idx = (_seriesHead - _seriesCount + i + SeriesLen) % SeriesLen;
                if (_seriesT[idx] > sinceSeriesT) series.Add(new double[] { _seriesT[idx], _seriesUp[idx], _seriesDown[idx] });
            }
            var alerts = _alerts.Where(a => a.Id > sinceAlertId).ToList();
            int active = _flows.Values.Count(f => !f.Closed);
            return new
            {
                v = _ver,
                now = NetUtil.NowMs(),
                mode = Mode, modeDetail = ModeDetail, elevated = Elevated, demo = Demo, paused = Paused,
                started = NetUtil.UnixMs(StartedUtc),
                rate = new { up = _rateUp, down = _rateDown },
                totals = new
                {
                    sent = _totalSent, recv = _totalRecv, conns = _flowId, active,
                    hosts = _hosts.Count, apps = _apps.Count,
                    countries = _hosts.Values.Select(h => h.Geo?.CountryCode).Where(c => c != null).Distinct().Count(),
                },
                hosts, apps, series, alerts,
                usage = sinceVer == 0 || _usageVer > sinceVer ? _usage : null,
                threats = Threats.Enabled,
                gone = new { hosts = gone.Where(g => g.host).Select(g => g.key), apps = gone.Where(g => !g.host).Select(g => g.key) },
                full = sinceVer == 0, reset,
            };
        }
    }

    private static object HostDto(RemoteHost h) => new
    {
        ip = h.IpStr, host = h.Host, hs = h.HostSource, kind = NetUtil.KindName(h.Kind),
        org = h.Asn?.Org, asn = h.Asn?.Number, cat = h.Category, svc = h.Service,
        cc = h.Geo?.CountryCode, country = h.Geo?.Country, region = h.Geo?.Region, city = h.Geo?.City,
        lat = h.Geo?.Lat, lon = h.Geo?.Lon,
        s = h.Sent, r = h.Recv, ru = h.RateUp, rd = h.RateDown, c = h.Conns, ac = h.ActiveConns,
        apps = h.Apps.ToArray(), ports = h.Ports.Take(12).ToArray(), pr = h.Protos.Select(p => p.ToString().ToUpperInvariant()).ToArray(),
        inb = h.InboundSeen, f = NetUtil.UnixMs(h.First), l = NetUtil.UnixMs(h.Last), thr = h.Threat,
    };

    private static object AppDto(AppInfo a) => new
    {
        key = a.Key, name = a.Name, path = a.Path, desc = a.Description, company = a.Company, pub = a.Publisher,
        sig = a.Signature, svcs = a.Services,
        s = a.Sent, r = a.Recv, ru = a.RateUp, rd = a.RateDown, c = a.Conns, ac = a.ActiveConns,
        hosts = a.Hosts.Count, countries = a.Countries.ToArray(), pids = a.Pids.Take(8).ToArray(),
        f = NetUtil.UnixMs(a.First), l = NetUtil.UnixMs(a.Last),
    };

    public object Flows(string scope, string? app, string? ip, int limit)
    {
        lock (_gate)
        {
            IEnumerable<Flow> q = _flows.Values;
            if (scope == "active") q = q.Where(f => !f.Closed);
            if (!string.IsNullOrEmpty(app)) q = q.Where(f => string.Equals(f.App, app, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(ip)) q = q.Where(f => f.Host.IpStr == ip);
            return q.OrderByDescending(f => f.Closed ? 0 : 1).ThenByDescending(f => f.RateUp + f.RateDown)
                .ThenByDescending(f => f.Last).Take(Math.Clamp(limit, 1, 5000))
                .Select(f => new
                {
                    id = f.Id, app = f.App, pid = f.Key.Pid, proto = f.Key.Proto.ToString().ToUpperInvariant(),
                    lip = f.Key.Local.ToString(), lport = f.Key.LocalPort, ip = f.Host.IpStr, port = f.Key.RemotePort,
                    svc = Classifier.ServiceName(f.Key.Proto, f.Inbound ? f.Key.LocalPort : f.Key.RemotePort),
                    s = f.Sent, r = f.Recv, ru = f.RateUp, rd = f.RateDown, inb = f.Inbound, closed = f.Closed,
                    state = f.TcpState ?? (f.Closed ? "Idle" : "Active"), rtx = f.Retransmits,
                    f = NetUtil.UnixMs(f.First), l = NetUtil.UnixMs(f.Last), end = f.Closed ? NetUtil.UnixMs(f.ClosedAt) : (long?)null,
                }).ToList();
        }
    }

    public object? HostDetail(string ip)
    {
        lock (_gate)
        {
            var h = _hosts.Values.FirstOrDefault(x => x.IpStr == ip);
            if (h == null) return null;
            var flows = _flows.Values.Where(f => f.Host == h).ToList();
            return new
            {
                host = HostDto(h),
                spark = h.Spark.ToArray(),
                byApp = flows.GroupBy(f => f.App).Select(g => new { app = g.Key, s = g.Sum(f => f.Sent), r = g.Sum(f => f.Recv), c = g.Count() })
                    .OrderByDescending(x => x.s + x.r).ToList(),
                byPort = flows.GroupBy(f => (f.Key.Proto, f.Inbound ? f.Key.LocalPort : f.Key.RemotePort))
                    .Select(g => new
                    {
                        proto = g.Key.Proto.ToString().ToUpperInvariant(), port = g.Key.Item2,
                        svc = Classifier.ServiceName(g.Key.Proto, g.Key.Item2), s = g.Sum(f => f.Sent), r = g.Sum(f => f.Recv), c = g.Count(),
                    }).OrderByDescending(x => x.s + x.r).ToList(),
                retransmits = flows.Sum(f => f.Retransmits),
                inbound = flows.Any(f => f.Inbound),
            };
        }
    }

    public object? AppLive(string key)
    {
        lock (_gate)
        {
            if (!_apps.TryGetValue(key, out var a)) return null;
            return new { app = AppDto(a), spark = a.Spark.ToArray() };
        }
    }

    public string? AppPath(string key)
    {
        lock (_gate) return _apps.TryGetValue(key, out var a) ? a.Path : null;
    }

    public List<AlertItem> RecentAlerts()
    {
        lock (_gate) return _alerts.ToList();
    }

    public (double up, double down) Rates()
    {
        lock (_gate) return (_rateUp, _rateDown);
    }

    public List<(string app, double rate)> TopAppsNow(int n)
    {
        lock (_gate) return _apps.Values.Where(a => a.RateUp + a.RateDown > 0).OrderByDescending(a => a.RateUp + a.RateDown)
            .Take(n).Select(a => (a.Description ?? a.Name, a.RateUp + a.RateDown)).ToList();
    }

    public void ResetSession()
    {
        lock (_gate)
        {
            _flows.Clear(); _hosts.Clear(); _apps.Clear(); _gone.Clear();
            _totalRecv = _totalSent = 0; _seriesCount = 0;
            _goneFloor = ++_ver;   // every open page (dashboard, widget) starts over
        }
    }

    public void ClearAlerts()
    {
        lock (_gate) _alerts.Clear();
    }

    public void Dispose()
    {
        _tick.Dispose();
        _flush.Dispose();
        Flush();
        Threats.Dispose();
        Geo.Dispose();
    }
}

public static class Fmt
{
    public static string Bytes(double b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return i == 0 ? $"{b:0} {u[i]}" : $"{b:0.#} {u[i]}";
    }

    public static string Rate(double bps) => Bytes(bps) + "/s";
}
