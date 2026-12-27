using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace ReadyNetworkWatch.Core;

/// <summary>
/// Opt-in lists of known-bad servers: Spamhaus DROP (networks run by spammers and criminals), abuse.ch Feodo Tracker
/// (botnet command-and-control servers) and any lists the user adds. Nothing is downloaded until the user turns the
/// feature on. Lists are cached in the data folder and refreshed in the background (Spamhaus asks for no more than once
/// an hour; this checks every 12 hours, and only downloads a list that changed). Matching runs entirely on this PC.
/// </summary>
public sealed partial class ThreatLists : IDisposable
{
    public sealed record Source(string Id, string Name, string Url, TimeSpan Every, string Info);

    private static readonly Source SpamhausV4 = new("spamhaus-v4", "Spamhaus DROP", "https://www.spamhaus.org/drop/drop_v4.json",
        TimeSpan.FromHours(12), "Networks hijacked or run by spammers and cyber-criminals");
    private static readonly Source SpamhausV6 = new("spamhaus-v6", "Spamhaus DROP (IPv6)", "https://www.spamhaus.org/drop/drop_v6.json",
        TimeSpan.FromHours(12), "The same list for IPv6 networks");
    private static readonly Source Feodo = new("feodo", "abuse.ch Feodo Tracker", "https://feodotracker.abuse.ch/downloads/ipblocklist_recommended.txt",
        TimeSpan.FromHours(2), "Botnet command-and-control servers (Dridex, Emotet, TrickBot, QakBot…)");

    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new();
        public uint[] V4Lo = Array.Empty<uint>(), V4Hi = Array.Empty<uint>();
        public int[] V4Src = Array.Empty<int>();
        public UInt128[] V6Lo = Array.Empty<UInt128>(), V6Hi = Array.Empty<UInt128>();
        public int[] V6Src = Array.Empty<int>();
        public Dictionary<string, int> Hosts = new(StringComparer.OrdinalIgnoreCase);
        public string[] Names = Array.Empty<string>();
    }

    private sealed class SourceState
    {
        public int Entries;
        public long Updated;       // unix ms the cached copy was fetched (or confirmed unchanged)
        public string? Error;
    }

    private readonly AppSettings _settings;
    private readonly bool _demo;
    private readonly string _dir = Path.Combine(AppPaths.DataDir, "threats");
    private readonly Dictionary<string, SourceState> _state = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly System.Threading.Timer _timer;
    private volatile Snapshot _snap = Snapshot.Empty;
    private string _loadedKey = "";

    public bool Updating { get; private set; }
    /// <summary>Raised after the lists change, so connections can be checked again.</summary>
    public event Action? Updated;

    public ThreatLists(AppSettings settings, bool demo)
    {
        _settings = settings;
        _demo = demo;
        // Load what is cached at once; download in the background (first check a minute after start).
        _ = Task.Run(() => RefreshAsync(force: false, download: false));
        _timer = new System.Threading.Timer(_ => _ = RefreshAsync(force: false, download: true), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));
    }

    public bool Enabled => _settings.Threats.Enabled;

    /// <summary>The sources the settings turn on.</summary>
    public List<Source> Sources()
    {
        var t = _settings.Threats;
        var list = new List<Source>();
        if (_demo) { list.Add(new Source("demo", "Sample list (demo)", "demo", TimeSpan.FromDays(365), "Made-up entries for trying the feature")); return list; }
        if (t.Spamhaus) { list.Add(SpamhausV4); list.Add(SpamhausV6); }
        if (t.Feodo) list.Add(Feodo);
        foreach (var u in t.CustomUrls)
            list.Add(new Source("custom-" + Hash(u), Uri.TryCreate(u, UriKind.Absolute, out var x) ? x.Host : u, u, TimeSpan.FromHours(12), "Added by you"));
        return list;
    }

    /// <summary>The list a server is on (by address, or by host name or a parent domain of it), or null.</summary>
    public string? Match(IPAddress ip, string? host)
    {
        var s = _snap;
        if (s.Names.Length == 0 || !Enabled) return null;
        ip = NetUtil.Normalize(ip);
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            uint v = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
            int i = Find(s.V4Lo, v);
            if (i >= 0 && v <= s.V4Hi[i]) return s.Names[s.V4Src[i]];
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var v = V6(ip);
            int i = Find(s.V6Lo, v);
            if (i >= 0 && v <= s.V6Hi[i]) return s.Names[s.V6Src[i]];
        }
        if (!string.IsNullOrEmpty(host) && s.Hosts.Count > 0)
        {
            var name = host.TrimEnd('.');
            while (true)
            {
                if (s.Hosts.TryGetValue(name, out var src)) return s.Names[src];
                int dot = name.IndexOf('.');
                if (dot < 0 || name.IndexOf('.', dot + 1) < 0) break;   // stop at the registered domain
                name = name[(dot + 1)..];
            }
        }
        return null;
    }

    /// <summary>Index of the last range starting at or below v (ranges are sorted and don't overlap).</summary>
    private static int Find<T>(T[] lo, T v) where T : IComparable<T>
    {
        int a = 0, b = lo.Length - 1, hit = -1;
        while (a <= b)
        {
            int m = (a + b) >>> 1;
            if (lo[m].CompareTo(v) <= 0) { hit = m; a = m + 1; } else b = m - 1;
        }
        return hit;
    }

    private static UInt128 V6(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        UInt128 v = 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }

    public object Status()
    {
        var s = _snap;
        lock (_gate)
        {
            return new
            {
                enabled = Enabled, updating = Updating, demo = _demo,
                total = s.V4Lo.Length + s.V6Lo.Length + s.Hosts.Count,
                sources = Sources().Select(src =>
                {
                    _state.TryGetValue(src.Id, out var st);
                    return new { id = src.Id, name = src.Name, url = src.Url, info = src.Info, entries = st?.Entries ?? 0, updated = st?.Updated ?? 0, error = st?.Error };
                }).ToList(),
            };
        }
    }

    /// <summary>
    /// Downloads lists that are due (or all, when forced and allowed), then rebuilds the lookup tables from the cached
    /// copies. With the feature off it only clears the tables.
    /// </summary>
    public async Task RefreshAsync(bool force, bool download = true)
    {
        if (!await _busy.WaitAsync(0)) return;
        try
        {
            if (!Enabled)
            {
                if (_snap.Names.Length > 0) { _snap = Snapshot.Empty; _loadedKey = ""; Updated?.Invoke(); }
                return;
            }
            var sources = Sources();
            bool changed = false;
            if (download && !_demo)
            {
                Updating = true;
                Directory.CreateDirectory(_dir);
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("ReadyNetworkWatch/" + (typeof(ThreatLists).Assembly.GetName().Version?.ToString(2) ?? "1.0"));
                foreach (var src in sources)
                {
                    var file = Path.Combine(_dir, src.Id + ".txt");
                    var age = File.Exists(file) ? DateTime.UtcNow - File.GetLastWriteTimeUtc(file) : TimeSpan.MaxValue;
                    // Even when forced, never ask a source again within the hour (Spamhaus's rule; polite for the rest).
                    if (age < (force ? TimeSpan.FromHours(1) : src.Every)) continue;
                    changed |= await FetchAsync(http, src, file);
                }
            }
            var key = string.Join("|", sources.Select(x => x.Id + ":" + (File.Exists(Path.Combine(_dir, x.Id + ".txt")) ? File.GetLastWriteTimeUtc(Path.Combine(_dir, x.Id + ".txt")).Ticks : 0)));
            if (changed || key != _loadedKey)
            {
                Build(sources);
                _loadedKey = key;
                Updated?.Invoke();
            }
        }
        catch (Exception ex) { Log.Error("Threat list refresh failed", ex); }
        finally { Updating = false; _busy.Release(); }
    }

    /// <summary>A list's name for the log: one the user added goes by its address, which is theirs to know.</summary>
    private static string LogName(Source src) => src.Id.StartsWith("custom-", StringComparison.Ordinal) ? PrivacyMask.Tag("list", src.Url) : src.Name;

    /// <summary>Downloads one list into its cache file. True when the file changed.</summary>
    private async Task<bool> FetchAsync(HttpClient http, Source src, string file)
    {
        lock (_gate) { if (!_state.ContainsKey(src.Id)) _state[src.Id] = new(); }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, src.Url);
            if (File.Exists(file)) req.Headers.IfModifiedSince = File.GetLastWriteTimeUtc(file);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (resp.StatusCode == HttpStatusCode.NotModified)
            {
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
                lock (_gate) { _state[src.Id].Error = null; _state[src.Id].Updated = NetUtil.NowMs(); }
                return false;
            }
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            if (resp.Content.Headers.ContentLength > 50_000_000) throw new InvalidDataException("The list is larger than 50 MB");
            var tmp = file + ".part";
            await using (var src2 = await resp.Content.ReadAsStreamAsync())
            await using (var dst = File.Create(tmp))
            {
                var buf = new byte[1 << 16];
                long total = 0; int n;
                while ((n = await src2.ReadAsync(buf)) > 0)
                {
                    total += n;
                    if (total > 50_000_000) throw new InvalidDataException("The list is larger than 50 MB");
                    await dst.WriteAsync(buf.AsMemory(0, n));
                }
            }
            File.Move(tmp, file, true);
            lock (_gate) { _state[src.Id].Error = null; _state[src.Id].Updated = NetUtil.NowMs(); }
            Log.Info($"Threat list {LogName(src)} downloaded");
            return true;
        }
        catch (Exception ex)
        {
            lock (_gate) _state[src.Id].Error = ex.Message;
            Log.Warn($"Threat list {LogName(src)} failed: {ex.Message}");
            return false;
        }
    }

    // ------------------------------------------------------------------ parsing

    [GeneratedRegex("\"cidr\"\\s*:\\s*\"([^\"]+)\"")]
    private static partial Regex CidrJson();

    private void Build(List<Source> sources)
    {
        var v4 = new List<(uint lo, uint hi, int src)>();
        var v6 = new List<(UInt128 lo, UInt128 hi, int src)>();
        var hosts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (var src in sources)
        {
            IEnumerable<string> lines;
            if (src.Id == "demo") lines = new[] { "# Sample entries for demo mode", "51.89.10.77", "203.0.113.0/24" };
            else
            {
                var file = Path.Combine(_dir, src.Id + ".txt");
                if (!File.Exists(file)) continue;
                lines = File.ReadLines(file);
            }
            int idx = names.Count, count = 0;
            names.Add(src.Name);
            foreach (var raw in lines)
            {
                if (count >= 2_000_000) break;
                var entry = ParseLine(raw);
                if (entry == null) continue;
                if (entry.Value.host != null) { if (hosts.TryAdd(entry.Value.host, idx)) count++; continue; }
                var (ip, bits) = (entry.Value.ip!, entry.Value.bits);
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    var b = ip.GetAddressBytes();
                    uint v = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
                    uint mask = bits == 0 ? 0 : uint.MaxValue << (32 - bits);
                    v4.Add((v & mask, (v & mask) | ~mask, idx));
                }
                else
                {
                    var v = V6(ip);
                    UInt128 mask = bits == 0 ? UInt128.Zero : UInt128.MaxValue << (128 - bits);
                    v6.Add((v & mask, (v & mask) | ~mask, idx));
                }
                count++;
            }
            lock (_gate)
            {
                if (!_state.TryGetValue(src.Id, out var st)) _state[src.Id] = st = new();
                st.Entries = count;
                if (st.Updated == 0) st.Updated = src.Id == "demo" ? NetUtil.NowMs() : NetUtil.UnixMs(File.GetLastWriteTimeUtc(Path.Combine(_dir, src.Id + ".txt")));
            }
        }

        // Sort and merge overlapping ranges, so one binary search finds the range covering an address.
        var snap = new Snapshot { Hosts = hosts, Names = names.ToArray() };
        v4.Sort((a, b) => a.lo.CompareTo(b.lo));
        var m4 = new List<(uint lo, uint hi, int src)>();
        foreach (var r in v4)
        {
            if (m4.Count > 0 && (ulong)r.lo <= (ulong)m4[^1].hi + 1) { if (r.hi > m4[^1].hi) m4[^1] = (m4[^1].lo, r.hi, m4[^1].src); }
            else m4.Add(r);
        }
        snap.V4Lo = m4.Select(x => x.lo).ToArray(); snap.V4Hi = m4.Select(x => x.hi).ToArray(); snap.V4Src = m4.Select(x => x.src).ToArray();
        v6.Sort((a, b) => a.lo.CompareTo(b.lo));
        var m6 = new List<(UInt128 lo, UInt128 hi, int src)>();
        foreach (var r in v6)
        {
            if (m6.Count > 0 && (m6[^1].hi == UInt128.MaxValue || r.lo <= m6[^1].hi + 1)) { if (r.hi > m6[^1].hi) m6[^1] = (m6[^1].lo, r.hi, m6[^1].src); }
            else m6.Add(r);
        }
        snap.V6Lo = m6.Select(x => x.lo).ToArray(); snap.V6Hi = m6.Select(x => x.hi).ToArray(); snap.V6Src = m6.Select(x => x.src).ToArray();
        _snap = snap;
        Log.Info($"Threat lists loaded: {snap.V4Lo.Length} IPv4 ranges, {snap.V6Lo.Length} IPv6 ranges, {hosts.Count} host names");
    }

    /// <summary>
    /// One list line: an address, a network (CIDR), a host name, a hosts-file line ("0.0.0.0 bad.example"), or a
    /// Spamhaus JSON line ({"cidr":"…"}). Comments (#, ;, //) and URLs are skipped.
    /// </summary>
    internal static (IPAddress? ip, int bits, string? host)? ParseLine(string raw)
    {
        var line = raw.Trim();
        if (line.Length == 0 || line[0] is '#' or ';' or '!' || line.StartsWith("//")) return null;
        if (line[0] == '{')
        {
            if (line.Contains("\"metadata\"")) return null;
            var m = CidrJson().Match(line);
            if (!m.Success) return null;
            line = m.Groups[1].Value;
        }
        if (line.Contains("://")) return null;
        int cut = line.IndexOfAny(new[] { '#', ';' });
        if (cut > 0) line = line[..cut].Trim();
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var tok = parts[0];
        // hosts file: "0.0.0.0 name" / "127.0.0.1 name"
        if (parts.Length >= 2 && (tok == "0.0.0.0" || tok == "127.0.0.1" || tok == "::" || tok == "::1"))
            return HostEntry(parts[1]);
        int bits = -1;      // "1.2.3.4 ; SBL123" and "1.2.3.0/24 SBL123" styles: the address comes first
        var slash = tok.IndexOf('/');
        var addr = slash > 0 ? tok[..slash] : tok;
        if (IPAddress.TryParse(addr, out var ip))
        {
            ip = NetUtil.Normalize(ip);
            int max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            if (slash > 0 && (!int.TryParse(tok[(slash + 1)..], out bits) || bits < 0 || bits > max)) return null;
            if (bits < 0) bits = max;
            // Never treat a whole huge block (or this PC's own ranges) as bad because of a broken entry.
            if (bits < (max == 32 ? 8 : 16)) return null;
            if (NetUtil.Classify(ip) is not AddrKind.Public) return null;
            return (ip, bits, null);
        }
        return HostEntry(tok);
    }

    private static (IPAddress?, int, string?)? HostEntry(string name)
    {
        name = name.Trim().TrimEnd('.').ToLowerInvariant();
        if (name.Length < 4 || name.Length > 253 || !name.Contains('.') || name is "localhost" or "localhost.localdomain" or "broadcasthost") return null;
        if (name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))) return null;
        if (IPAddress.TryParse(name, out _)) return null;
        return (null, 0, name);
    }

    private static string Hash(string s)
    {
        uint h = 2166136261;
        foreach (var c in s) { h ^= c; h *= 16777619; }
        return h.ToString("x8");
    }

    public void Dispose() => _timer.Dispose();
}
