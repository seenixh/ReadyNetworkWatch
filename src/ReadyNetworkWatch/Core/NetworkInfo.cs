using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ReadyNetworkWatch.Core;

/// <summary>Wi-Fi link details from the Windows WLAN service.</summary>
public sealed class WifiInfo
{
    public string? Ssid { get; set; }
    public int Signal { get; set; }            // 0–100 (Windows' signal quality)
    public int? Rssi { get; set; }             // dBm
    public string? Phy { get; set; }           // "Wi-Fi 6 (802.11ax)"
    public int? Channel { get; set; }
    public string? Band { get; set; }          // "2.4 GHz" | "5 GHz" | "6 GHz"
    public long RxBps { get; set; }            // link rates the adapter reports
    public long TxBps { get; set; }
    /// <summary>ok, or denied when Windows' location privacy setting hides Wi-Fi details from desktop apps.</summary>
    public string Access { get; set; } = "ok";
}

/// <summary>One network adapter and the network it is connected to.</summary>
public sealed class NetAdapter
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";       // "Wi-Fi", "Ethernet 2"
    public string Description { get; set; } = "";
    public string Kind { get; set; } = "other";  // wifi | ethernet | vpn | cellular | virtual | other
    public string? Network { get; set; }         // Wi-Fi name or Windows' network profile name ("Network 2")
    public bool Up { get; set; }
    public long LinkBps { get; set; }
    public List<string> Ipv4 { get; set; } = new();
    public List<string> Ipv6 { get; set; } = new();
    public string? Gateway { get; set; }
    public List<string> Dns { get; set; } = new();
    public WifiInfo? Wifi { get; set; }

    /// <summary>How flows over this adapter are grouped: "wifi|Home-5G", "ethernet|Network 2", "vpn|WireGuard".</summary>
    public string Key => $"{Kind}|{Network ?? Name}";
}

/// <summary>
/// Which adapter and network each local address belongs to, so traffic can be split by network (Wi-Fi by name,
/// Ethernet, VPN). Refreshed every 30 seconds and whenever addresses change; lookups only read the cached map.
/// </summary>
public static class NetworkInfo
{
    public const string Unknown = "other|Unknown network";

    private static volatile Dictionary<IPAddress, string> _byIp = new();
    private static volatile List<NetAdapter> _adapters = new();
    private static volatile string? _primary4, _primary6;   // the main connection, for sockets bound to "any" address
    private static DateTime _at = DateTime.MinValue;
    private static readonly object Gate = new();
    private static int _refreshing;
    private static volatile bool _ready;

    static NetworkInfo()
    {
        NetworkChange.NetworkAddressChanged += (_, _) => { lock (Gate) _at = DateTime.MinValue; };
    }

    /// <summary>
    /// The network key for a flow's local address ("wifi|Home-5G"). Only the very first call waits for the adapter list
    /// (so connections already open at startup are not all filed as unknown); later refreshes run in the background.
    /// </summary>
    public static string KeyFor(IPAddress local)
    {
        if (!_ready) lock (Gate) { if (!_ready) Refresh(); }
        else if ((DateTime.UtcNow - _at).TotalSeconds > 30 && Interlocked.Exchange(ref _refreshing, 1) == 0)
            ThreadPool.QueueUserWorkItem(_ => { try { Refresh(); } finally { Interlocked.Exchange(ref _refreshing, 0); } });
        local = Unscoped(NetUtil.Normalize(local));
        if (IPAddress.IsLoopback(local)) return "loopback|This PC";
        if (_byIp.TryGetValue(local, out var k)) return k;
        if (local.Equals(IPAddress.Any)) return _primary4 ?? Unknown;
        if (local.Equals(IPAddress.IPv6Any)) return _primary6 ?? _primary4 ?? Unknown;
        // Not one of this PC's addresses: multicast and broadcast from other devices is recorded under the sender's
        // address. It arrived over the adapter on the sender's subnet (link-local senders: the main connection).
        var bytes = local.GetAddressBytes();
        foreach (var s in _subnets) if (s.Contains(bytes)) return s.Key;
        if (local.IsIPv6LinkLocal) return _primary6 ?? _primary4 ?? Unknown;
        return Unknown;
    }

    /// <summary>Windows gives link-local addresses a scope ("fe80::1%20"); captured addresses have none.</summary>
    private static IPAddress Unscoped(IPAddress a) => a.AddressFamily == AddressFamily.InterNetworkV6 && a.ScopeId != 0 ? new IPAddress(a.GetAddressBytes()) : a;

    private sealed record Subnet(byte[] Net, int Prefix, string Key)
    {
        public bool Contains(byte[] addr)
        {
            if (addr.Length != Net.Length) return false;
            int full = Prefix / 8, rem = Prefix % 8;
            for (int i = 0; i < full; i++) if (addr[i] != Net[i]) return false;
            if (rem == 0) return true;
            int mask = (0xFF << (8 - rem)) & 0xFF;
            return (addr[full] & mask) == (Net[full] & mask);
        }
    }

    private static volatile List<Subnet> _subnets = new();

    // Windows lists packet filters, QoS schedulers and WAN miniports as adapters that are "up"; none carries traffic of its own.
    private static readonly string[] NotAdapters =
    {
        "-qos packet scheduler-", "lightweight filter", "light-weight filter", "wan miniport", "native wifi filter", "packet driver",
        "kernel debug", "-virtual wifi filter", "teredo", "6to4", "isatap", "ip-https",
    };

    /// <summary>All adapters that are up (and not loopback), with Wi-Fi details; refreshed if older than maxAge.</summary>
    public static List<NetAdapter> Adapters(TimeSpan? maxAge = null)
    {
        if ((DateTime.UtcNow - _at) > (maxAge ?? TimeSpan.FromSeconds(10))) Refresh();
        return _adapters;
    }

    public static void Refresh()
    {
        var list = new List<NetAdapter>();
        var map = new Dictionary<IPAddress, string>();
        var subnets = new List<Subnet>();
        Dictionary<Guid, WifiInfo>? wifi = null;
        try { wifi = Wlan.Query(); } catch (Exception ex) { Log.Warn("Wi-Fi details unavailable: " + ex.Message); }
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var a = new NetAdapter
                {
                    Id = ni.Id, Name = ni.Name, Description = ni.Description, Kind = KindOf(ni),
                    Up = ni.OperationalStatus == OperationalStatus.Up, LinkBps = Math.Max(0, ni.Speed),
                };
                IPInterfaceProperties? ip = null;
                try { ip = ni.GetIPProperties(); } catch { }
                if (ip != null)
                {
                    foreach (var ua in ip.UnicastAddresses)
                    {
                        var addr = NetUtil.Normalize(ua.Address);
                        if (addr.AddressFamily == AddressFamily.InterNetwork) a.Ipv4.Add(addr.ToString());
                        else if (!addr.IsIPv6LinkLocal) a.Ipv6.Add(addr.ToString());
                    }
                    var gw = ip.GatewayAddresses.Select(g => g.Address)
                        .Where(g => !g.Equals(IPAddress.Any) && !g.Equals(IPAddress.IPv6Any))
                        .OrderBy(g => g.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault();
                    a.Gateway = gw?.ToString();
                    a.Dns = ip.DnsAddresses.Take(4).Select(d => d.ToString()).ToList();
                }
                if (wifi != null && Guid.TryParse(ni.Id, out var g2) && wifi.TryGetValue(g2, out var w))
                {
                    a.Wifi = w;
                    if (a.Kind is "other" or "ethernet") a.Kind = "wifi";
                    a.Network = w.Ssid;
                }
                if (a.Up && a.Network == null && a.Kind is "wifi" or "ethernet" or "cellular" or "vpn")
                    a.Network = ProfileName(a, ip);
                PrivacyMask.AddNetwork(a.Network);          // never in the log, not even inside an error message
                if (!a.Up) continue;
                // No address of its own (filter drivers, miniports, unplugged virtual adapters): nothing to show or test.
                if (a.Ipv4.Count == 0 && a.Ipv6.Count == 0) continue;
                var nm = (ni.Name + " " + ni.Description).ToLowerInvariant();
                if (NotAdapters.Any(nm.Contains)) continue;
                list.Add(a);
                if (ip != null)
                    foreach (var ua in ip.UnicastAddresses)
                    {
                        var addr = Unscoped(NetUtil.Normalize(ua.Address));
                        map[addr] = a.Key;
                        int bits = addr.AddressFamily == AddressFamily.InterNetwork ? 32 : 128, p = 0;
                        try { p = ua.PrefixLength; } catch { }
                        // Link-local ranges are the same on every adapter, so they say nothing about which one.
                        if (p > 0 && p < bits && !addr.IsIPv6LinkLocal && !(bits == 32 && addr.GetAddressBytes() is [169, 254, ..]))
                            subnets.Add(new Subnet(addr.GetAddressBytes(), p, a.Key));
                    }
            }
        }
        catch (Exception ex) { Log.Warn("Listing network adapters failed: " + ex.Message); }
        // Physical connections first, busiest kinds first.
        int Rank(NetAdapter a) => a.Kind switch { "ethernet" => 0, "wifi" => 1, "vpn" => 2, "cellular" => 3, _ => 4 } + (a.Gateway == null ? 10 : 0);
        var ordered = list.OrderBy(Rank).ThenBy(a => a.Name).ToList();
        // The main connection: a VPN that has a gateway wins (it carries the traffic), else the best-ranked one with a gateway.
        NetAdapter? Primary(Func<NetAdapter, bool> has) =>
            ordered.FirstOrDefault(a => a.Kind == "vpn" && a.Gateway != null && has(a)) ?? ordered.FirstOrDefault(a => a.Gateway != null && has(a));
        _primary4 = Primary(a => a.Ipv4.Count > 0)?.Key;
        _primary6 = Primary(a => a.Ipv6.Count > 0)?.Key;
        _adapters = ordered;
        _subnets = subnets.OrderByDescending(s => s.Prefix).ToList();   // the most specific subnet wins
        _byIp = map;
        lock (Gate) _at = DateTime.UtcNow;
        _ready = true;
    }

    private static readonly string[] VpnWords =
    {
        "vpn", "wireguard", "wintun", "tap-windows", "openvpn", "anyconnect", "tailscale", "zerotier", "fortinet", "fortissl",
        "pangp", "globalprotect", "juniper", "pulse secure", "sonicwall", "nordlynx", "mullvad", "proton", "cloudflare warp",
        "expressvpn", "surfshark", "check point", "f5 access",
    };
    private static readonly string[] VirtualWords = { "hyper-v", "vethernet", "virtualbox", "vmware", "wsl", "docker", "virtual adapter", "loopback", "npcap" };

    private static string KindOf(NetworkInterface ni)
    {
        var d = (ni.Description + " " + ni.Name).ToLowerInvariant();
        if (VpnWords.Any(d.Contains) || ni.NetworkInterfaceType is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel) return "vpn";
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) return "wifi";
        if (ni.NetworkInterfaceType is NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2) return "cellular";
        if (VirtualWords.Any(d.Contains)) return "virtual";
        if (d.Contains("bluetooth")) return "other";
        if (ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Ethernet3Megabit) return "ethernet";
        return "other";
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint macLen);

    /// <summary>
    /// The name Windows gave this network ("Network 2", or the Wi-Fi name): found from the router's hardware address
    /// in Windows' network list, which works even when Wi-Fi details are hidden by the location privacy setting.
    /// </summary>
    private static string? ProfileName(NetAdapter a, IPInterfaceProperties? ip)
    {
        try
        {
            var gw = ip?.GatewayAddresses.Select(g => g.Address).FirstOrDefault(g => g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any));
            if (gw == null) return null;
            var mac = new byte[6]; uint len = 6;
            if (SendARP(BitConverter.ToUInt32(gw.GetAddressBytes(), 0), 0, mac, ref len) != 0 || len < 6) return null;
            const string root = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\NetworkList";
            using var sigs = Registry.LocalMachine.OpenSubKey(root + @"\Signatures\Unmanaged");
            using var profiles = Registry.LocalMachine.OpenSubKey(root + @"\Profiles");
            if (sigs == null || profiles == null) return null;
            string? best = null; long bestAt = -1;
            foreach (var sub in sigs.GetSubKeyNames())
            {
                using var k = sigs.OpenSubKey(sub);
                if (k?.GetValue("DefaultGatewayMac") is not byte[] m || m.Length < 6 || !m.AsSpan(0, 6).SequenceEqual(mac)) continue;
                if (k.GetValue("ProfileGuid") is not string guid) continue;
                using var p = profiles.OpenSubKey(guid);
                if (p?.GetValue("ProfileName") is not string name) continue;
                // NameType 71 = wireless, 6 = wired: prefer the profile of this adapter's kind, then the latest used.
                int type = p.GetValue("NameType") is int t ? t : 0;
                bool sameKind = a.Kind == "wifi" ? type == 71 : a.Kind == "ethernet" ? type == 6 : true;
                long at = p.GetValue("DateLastConnected") is byte[] st && st.Length >= 16 ? SystemTimeTicks(st) : 0;
                long score = (sameKind ? 1L << 62 : 0) + at;
                if (score > bestAt) { bestAt = score; best = name; }
            }
            return best;
        }
        catch { return null; }
    }

    private static long SystemTimeTicks(byte[] st)
    {
        try
        {
            int U(int i) => st[i] | st[i + 1] << 8;
            return new DateTime(U(0), U(2), U(6), U(8), U(10), U(12)).Ticks;
        }
        catch { return 0; }
    }

    public static string KindLabel(string kind) => kind switch
    {
        "wifi" => "Wi-Fi", "ethernet" => "Ethernet", "vpn" => "VPN", "cellular" => "Mobile broadband", "virtual" => "Virtual adapter",
        "loopback" => "This PC", _ => "Other",
    };

    // ------------------------------------------------------------------ WLAN API

    private static class Wlan
    {
        [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiated, out IntPtr handle);
        [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
        [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
        [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr handle, ref Guid iface, int opCode, IntPtr reserved, out int size, out IntPtr data, out int valueType);
        [DllImport("wlanapi.dll")] private static extern uint WlanGetNetworkBssList(IntPtr handle, ref Guid iface, IntPtr ssid, int bssType, bool securityEnabled, IntPtr reserved, out IntPtr list);
        [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr mem);

        private const int OpCurrentConnection = 7, OpChannel = 8, OpRssi = 0x10000102;
        private const int InterfaceInfoSize = 532, StateConnected = 1;

        public static Dictionary<Guid, WifiInfo> Query()
        {
            var result = new Dictionary<Guid, WifiInfo>();
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out var h) != 0) return result;   // no WLAN service (desktop without Wi-Fi)
            try
            {
                if (WlanEnumInterfaces(h, IntPtr.Zero, out var list) != 0) return result;
                try
                {
                    int n = Marshal.ReadInt32(list);
                    for (int i = 0; i < n; i++)
                    {
                        var item = list + 8 + i * InterfaceInfoSize;
                        var guid = Marshal.PtrToStructure<Guid>(item);
                        int state = Marshal.ReadInt32(item + 16 + 512);
                        if (state != StateConnected) continue;
                        result[guid] = Connection(h, guid);
                    }
                }
                finally { WlanFreeMemory(list); }
            }
            finally { WlanCloseHandle(h, IntPtr.Zero); }
            return result;
        }

        private static WifiInfo Connection(IntPtr h, Guid guid)
        {
            var w = new WifiInfo();
            uint err = WlanQueryInterface(h, ref guid, OpCurrentConnection, IntPtr.Zero, out _, out var p, out _);
            if (err == 5) { w.Access = "denied"; return w; }   // the location privacy setting hides it
            if (err != 0) { w.Access = "error"; return w; }
            byte[] bssid = new byte[6];
            try
            {
                // WLAN_CONNECTION_ATTRIBUTES: association attributes start at 520 (after the 256-character profile name).
                int ssidLen = Math.Clamp(Marshal.ReadInt32(p + 520), 0, 32);
                var ssid = new byte[ssidLen];
                Marshal.Copy(p + 524, ssid, 0, ssidLen);
                w.Ssid = ssidLen > 0 ? System.Text.Encoding.UTF8.GetString(ssid) : null;
                Marshal.Copy(p + 560, bssid, 0, 6);
                w.Phy = PhyLabel(Marshal.ReadInt32(p + 568));
                w.Signal = Marshal.ReadInt32(p + 576);
                w.RxBps = (long)(uint)Marshal.ReadInt32(p + 580) * 1000;
                w.TxBps = (long)(uint)Marshal.ReadInt32(p + 584) * 1000;
            }
            finally { WlanFreeMemory(p); }

            if (WlanQueryInterface(h, ref guid, OpChannel, IntPtr.Zero, out _, out var c, out _) == 0)
            {
                try { w.Channel = Marshal.ReadInt32(c); } finally { WlanFreeMemory(c); }
            }
            if (WlanQueryInterface(h, ref guid, OpRssi, IntPtr.Zero, out _, out var r, out _) == 0)
            {
                try { w.Rssi = Marshal.ReadInt32(r); } finally { WlanFreeMemory(r); }
            }
            // The access point's frequency tells 2.4, 5 and 6 GHz apart (channel numbers repeat between 5 and 6 GHz).
            if (WlanGetNetworkBssList(h, ref guid, IntPtr.Zero, 1, false, IntPtr.Zero, out var bl) == 0)
            {
                try
                {
                    int count = Marshal.ReadInt32(bl + 4);
                    for (int i = 0; i < count; i++)
                    {
                        var e = bl + 8 + i * 360;
                        var mac = new byte[6];
                        Marshal.Copy(e + 40, mac, 0, 6);
                        if (!mac.SequenceEqual(bssid)) continue;
                        int khz = Marshal.ReadInt32(e + 92);
                        w.Band = khz >= 5_925_000 ? "6 GHz" : khz >= 4_900_000 ? "5 GHz" : khz > 0 ? "2.4 GHz" : null;
                        w.Rssi ??= Marshal.ReadInt32(e + 56);
                        break;
                    }
                }
                finally { WlanFreeMemory(bl); }
            }
            w.Band ??= w.Channel is > 0 and <= 14 ? "2.4 GHz" : w.Channel > 14 ? "5 GHz" : null;
            return w;
        }

        private static string PhyLabel(int t) => t switch
        {
            4 => "802.11a", 5 => "802.11b", 6 => "802.11g", 7 => "Wi-Fi 4 (802.11n)", 8 => "Wi-Fi 5 (802.11ac)",
            9 => "WiGig (802.11ad)", 10 => "Wi-Fi 6 (802.11ax)", 11 => "Wi-Fi 7 (802.11be)", _ => "Wi-Fi",
        };
    }
}
