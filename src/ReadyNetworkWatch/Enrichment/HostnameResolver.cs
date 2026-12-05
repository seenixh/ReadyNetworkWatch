using System.Collections.Concurrent;
using System.Management;
using System.Net;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Enrichment;

/// <summary>
/// Resolves remote IPs to names. Priority: the name the app actually looked up (DNS client events / cache)
/// over reverse DNS (PTR), because "www.youtube.com" is more meaningful than "lga25s71-in-f14.1e100.net".
/// </summary>
public sealed class HostnameResolver
{
    private readonly ConcurrentDictionary<IPAddress, string> _forward = new();
    private readonly ConcurrentDictionary<IPAddress, string?> _ptr = new();
    private readonly ConcurrentDictionary<string, DomainStat> _queries = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _ptrLimit = new(4);

    public sealed class DomainStat
    {
        public string Name = "";
        public int Count;
        public long Last;
    }

    /// <summary>Raised when a forward name becomes known for an IP.</summary>
    public event Action<IPAddress, string>? NameLearned;

    public bool ReverseEnabled { get; set; } = true;

    public string? Forward(IPAddress ip) => _forward.TryGetValue(ip, out var n) ? n : null;

    public void LearnForward(IPAddress ip, string name, bool countQuery = false)
    {
        ip = NetUtil.Normalize(ip);
        name = name.TrimEnd('.');
        if (name.Length == 0) return;
        var old = _forward.TryGetValue(ip, out var o) ? o : null;
        _forward[ip] = name;
        if (old != name) NameLearned?.Invoke(ip, name);
    }

    public void CountQuery(string name)
    {
        var st = _queries.GetOrAdd(name.TrimEnd('.'), n => new DomainStat { Name = n });
        Interlocked.Increment(ref st.Count);
        st.Last = NetUtil.NowMs();
    }

    public List<DomainStat> Queries => _queries.Values.ToList();

    /// <summary>Parses the QueryResults field of DNS-Client event 3008, e.g. "type: 5 a.b.com;::ffff:1.2.3.4;".</summary>
    public void LearnFromDnsEvent(string queryName, string? results)
    {
        if (string.IsNullOrWhiteSpace(queryName)) return;
        CountQuery(queryName);
        if (string.IsNullOrEmpty(results)) return;
        foreach (var raw in results.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith("type", StringComparison.OrdinalIgnoreCase)) continue;
            if (IPAddress.TryParse(raw, out var ip)) LearnForward(ip, queryName);
        }
    }

    /// <summary>Seeds names from the Windows DNS client cache (needs admin rights on recent Windows).</summary>
    public int LoadDnsCache()
    {
        int n = 0;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\StandardCimv2",
                "SELECT Entry, Data, Type FROM MSFT_DNSClientCache");
            foreach (ManagementObject mo in searcher.Get())
            {
                using (mo)
                {
                    var type = Convert.ToInt32(mo["Type"] ?? 0);
                    if (type != 1 && type != 28) continue;   // A / AAAA
                    var entry = mo["Entry"]?.ToString();
                    var data = mo["Data"]?.ToString();
                    if (entry != null && data != null && IPAddress.TryParse(data, out var ip) && !_forward.ContainsKey(NetUtil.Normalize(ip)))
                    {
                        LearnForward(ip, entry);
                        n++;
                    }
                }
            }
        }
        catch (Exception ex) { Log.Warn("DNS cache read failed: " + ex.Message); }
        return n;
    }

    /// <summary>Reverse lookup (PTR). Cached, rate-limited, never blocks the caller.</summary>
    public async Task<string?> ReverseAsync(IPAddress ip)
    {
        if (!ReverseEnabled) return null;
        if (_ptr.TryGetValue(ip, out var cached)) return cached;
        await _ptrLimit.WaitAsync();
        try
        {
            if (_ptr.TryGetValue(ip, out cached)) return cached;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            string? name = null;
            try
            {
                var entry = await Dns.GetHostEntryAsync(ip.ToString(), cts.Token);
                if (!string.IsNullOrEmpty(entry.HostName) && entry.HostName != ip.ToString()) name = entry.HostName;
            }
            catch { }
            _ptr[ip] = name;
            return name;
        }
        finally { _ptrLimit.Release(); }
    }
}
