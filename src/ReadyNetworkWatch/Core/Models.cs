using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ReadyNetworkWatch.Core;

public enum Proto : byte { Tcp = 6, Udp = 17 }

public enum AddrKind : byte { Public, Private, Loopback, LinkLocal, Multicast, Unspecified }

public readonly record struct FlowKey(int Pid, Proto Proto, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort);

public sealed class GeoInfo
{
    public string? CountryCode { get; init; }
    public string? Country { get; init; }
    public string? Region { get; init; }
    public string? City { get; init; }
    public string? Continent { get; init; }
    public double? Lat { get; init; }
    public double? Lon { get; init; }
}

public sealed class AsnInfo
{
    public long Number { get; init; }
    public string? Org { get; init; }
}

/// <summary>Rolling per-second history used for sparklines.</summary>
public sealed class Spark
{
    public const int Len = 60;
    private readonly float[] _v = new float[Len];
    private int _head;

    public void Push(float v) { _v[_head] = v; _head = (_head + 1) % Len; }

    public float[] ToArray()
    {
        var a = new float[Len];
        for (int i = 0; i < Len; i++) a[i] = _v[(_head + i) % Len];
        return a;
    }

    public bool AllZero()
    {
        foreach (var x in _v) if (x != 0) return false;
        return true;
    }
}

public sealed class Flow
{
    public long Id;
    public FlowKey Key;
    public string App = "";
    public RemoteHost Host = null!;
    public long Sent, Recv;
    public long SecSent, SecRecv;      // accumulators for the current second
    public double RateUp, RateDown;    // bytes/sec, last second
    public DateTime First, Last;
    public bool Inbound;
    public bool Closed;
    public DateTime ClosedAt;
    public int Retransmits;
    public string? TcpState;
    public string Net = "";            // the network it went over ("wifi|Home", "ethernet|Network 2"); see NetworkInfo
}

public sealed class RemoteHost
{
    public required IPAddress Ip;
    public required string IpStr;
    public AddrKind Kind;
    public string? Host;
    public string? HostSource;     // dns | ptr | cache | demo
    public GeoInfo? Geo;
    public AsnInfo? Asn;
    public string Category = "Other";
    public string? Service;        // friendly organisation / service label, e.g. "Google"
    public long Sent, Recv;
    public long SecSent, SecRecv;
    public double RateUp, RateDown;
    public int Conns, ActiveConns;
    public DateTime First, Last;
    public readonly HashSet<string> Apps = new(StringComparer.OrdinalIgnoreCase);
    public readonly HashSet<int> Ports = new();
    public readonly HashSet<Proto> Protos = new();
    public bool InboundSeen;
    public string? Threat;         // the blocklist this server is on (opt-in threat lists), or null
    public long Ver;
    public readonly Spark Spark = new();
    public bool Enriched;
    public bool Dirty = true;      // metadata needs persisting
}

public sealed class AppInfo
{
    public required string Key;          // stable identity, e.g. "chrome.exe" or "svchost.exe (wuauserv)"
    public string Name = "";             // exe name
    public string? Path;
    public string? Description;
    public string? Company;
    public string? Publisher;
    public string Signature = "unknown"; // unknown | valid | unsigned | invalid
    public string? Services;             // svchost-hosted services, display names
    public long Sent, Recv;
    public long SecSent, SecRecv;
    public double RateUp, RateDown;
    public int Conns, ActiveConns;
    public DateTime First, Last;
    public readonly HashSet<int> Pids = new();
    public readonly HashSet<string> Hosts = new();
    public readonly HashSet<string> Countries = new();
    public long Ver;
    public readonly Spark Spark = new();
    public readonly Queue<(DateTime t, long sent)> UploadWindow = new();
    public bool Dirty = true;
    public bool FirstEverSeen;           // never seen in history before this session
}

public sealed class AlertItem
{
    public long Id { get; set; }
    public long Time { get; set; }          // unix ms
    public string Kind { get; set; } = "";   // new-app | new-country | upload | inbound | unsigned | threat | watch | usage | info
    public string Severity { get; set; } = "info"; // info | warning | serious | critical
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? App { get; set; }
    public string? Ip { get; set; }
}

public static class NetUtil
{
    private static HashSet<IPAddress> _local = new();
    private static DateTime _localAt = DateTime.MinValue;
    private static readonly object Gate = new();

    static NetUtil()
    {
        NetworkChange.NetworkAddressChanged += (_, _) => { lock (Gate) _localAt = DateTime.MinValue; };
    }

    public static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    public static bool IsLocalAddress(IPAddress ip)
    {
        HashSet<IPAddress> set;
        lock (Gate)
        {
            if ((DateTime.UtcNow - _localAt).TotalSeconds > 30) Refresh();
            set = _local;
        }
        return set.Contains(ip) || IPAddress.IsLoopback(ip);
    }

    private static void Refresh()
    {
        var s = new HashSet<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    s.Add(Normalize(ua.Address));
        }
        catch { }
        _local = s;
        _localAt = DateTime.UtcNow;
    }

    public static AddrKind Classify(IPAddress ip)
    {
        ip = Normalize(ip);
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return AddrKind.Unspecified;
        if (IPAddress.IsLoopback(ip)) return AddrKind.Loopback;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] >= 224) return AddrKind.Multicast;  // multicast + reserved + broadcast
            if (b[0] == 10) return AddrKind.Private;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return AddrKind.Private;
            if (b[0] == 192 && b[1] == 168) return AddrKind.Private;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return AddrKind.Private; // CGNAT
            if (b[0] == 169 && b[1] == 254) return AddrKind.LinkLocal;
            if (b[0] == 0) return AddrKind.Unspecified;
            return AddrKind.Public;
        }
        if (ip.IsIPv6Multicast) return AddrKind.Multicast;
        if (ip.IsIPv6LinkLocal) return AddrKind.LinkLocal;
        if (ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal) return AddrKind.Private;
        return AddrKind.Public;
    }

    public static string KindName(AddrKind k) => k switch
    {
        AddrKind.Public => "public",
        AddrKind.Private => "lan",
        AddrKind.LinkLocal => "lan",
        AddrKind.Loopback => "loopback",
        AddrKind.Multicast => "multicast",
        _ => "other",
    };

    public static long UnixMs(DateTime utc) => new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();
    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
