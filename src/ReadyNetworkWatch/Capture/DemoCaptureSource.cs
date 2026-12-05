using System.Net;
using ReadyNetworkWatch.Core;
using ReadyNetworkWatch.Enrichment;

namespace ReadyNetworkWatch.Capture;

/// <summary>
/// Synthetic traffic for trying the app without admin rights or a geolocation database (start with --demo).
/// Data is clearly flagged as demo in the UI and stored in a separate history file.
/// </summary>
public sealed class DemoCaptureSource : IDisposable
{
    private sealed record DemoHost(string Ip, string Host, string Cc, string Country, string Region, string City,
        double Lat, double Lon, long Asn, string Org);

    private sealed record DemoApp(string Key, string Desc, string Company, string? Publisher, string Sig, string Path,
        double Weight, double RecvRatio, string[] Hosts, int Port, Proto Proto);

    private static readonly DemoHost[] Hosts =
    {
        new("142.250.80.46", "www.google.com", "US", "United States", "California", "Mountain View", 37.4056, -122.0775, 15169, "Google LLC"),
        new("142.250.65.78", "rr4---sn-ab5l6nr6.googlevideo.com", "US", "United States", "New York", "New York", 40.7128, -74.006, 15169, "Google LLC"),
        new("172.217.16.142", "www.youtube.com", "GB", "United Kingdom", "England", "London", 51.5074, -0.1278, 15169, "Google LLC"),
        new("142.251.40.226", "securepubads.g.doubleclick.net", "US", "United States", "New York", "New York", 40.7128, -74.006, 15169, "Google LLC"),
        new("104.16.132.229", "discord.com", "US", "United States", "California", "San Francisco", 37.7749, -122.4194, 13335, "Cloudflare, Inc."),
        new("104.18.32.47", "cdn.discordapp.com", "US", "United States", "California", "San Francisco", 37.7749, -122.4194, 13335, "Cloudflare, Inc."),
        new("162.159.135.232", "gateway.discord.gg", "US", "United States", "California", "San Francisco", 37.7749, -122.4194, 13335, "Cloudflare, Inc."),
        new("66.22.231.190", "brazil1234.discord.media", "BR", "Brazil", "São Paulo", "São Paulo", -23.5505, -46.6333, 49544, "i3D.net B.V"),
        new("151.101.1.140", "www.reddit.com", "US", "United States", "California", "San Francisco", 37.7749, -122.4194, 54113, "Fastly, Inc."),
        new("151.101.65.69", "i.redd.it", "US", "United States", "California", "San Francisco", 37.7749, -122.4194, 54113, "Fastly, Inc."),
        new("160.79.104.10", "claude.ai", "US", "United States", "California", "San Francisco", 37.7749, -122.4194, 399358, "Anthropic, PBC"),
        new("13.107.42.14", "teams.microsoft.com", "US", "United States", "Washington", "Redmond", 47.674, -122.1215, 8068, "Microsoft Corporation"),
        new("52.113.194.132", "teams.events.data.microsoft.com", "US", "United States", "Virginia", "Boydton", 36.6676, -78.3875, 8075, "Microsoft Corporation"),
        new("20.42.65.92", "v10.events.data.microsoft.com", "US", "United States", "Virginia", "Boydton", 36.6676, -78.3875, 8075, "Microsoft Corporation"),
        new("40.126.31.67", "login.microsoftonline.com", "IE", "Ireland", "Leinster", "Dublin", 53.3498, -6.2603, 8075, "Microsoft Corporation"),
        new("13.69.239.72", "settings-win.data.microsoft.com", "NL", "Netherlands", "North Holland", "Amsterdam", 52.3676, 4.9041, 8075, "Microsoft Corporation"),
        new("20.190.160.20", "onedrive.live.com", "US", "United States", "Washington", "Quincy", 47.2343, -119.8526, 8075, "Microsoft Corporation"),
        new("23.211.124.80", "download.windowsupdate.com", "DE", "Germany", "Hesse", "Frankfurt am Main", 50.1109, 8.6821, 20940, "Akamai International B.V."),
        new("2.21.20.144", "www.microsoft.com", "DE", "Germany", "Hesse", "Frankfurt am Main", 50.1109, 8.6821, 20940, "Akamai International B.V."),
        new("204.79.197.200", "www.bing.com", "US", "United States", "Washington", "Redmond", 47.674, -122.1215, 8068, "Microsoft Corporation"),
        new("162.254.193.6", "cm1-sea1.cm.steampowered.com", "US", "United States", "Washington", "Seattle", 47.6062, -122.3321, 32590, "Valve Corporation"),
        new("23.62.236.62", "cdn.akamai.steamstatic.com", "US", "United States", "Illinois", "Chicago", 41.8781, -87.6298, 20940, "Akamai International B.V."),
        new("155.133.252.39", "sto1.valve.net", "SE", "Sweden", "Stockholm", "Stockholm", 59.3293, 18.0686, 32590, "Valve Corporation"),
        new("159.69.33.100", "static.100.33.69.159.clients.your-server.de", "DE", "Germany", "Saxony", "Falkenstein", 50.4779, 12.3713, 24940, "Hetzner Online GmbH"),
        new("54.239.28.85", "www.amazon.com", "US", "United States", "Virginia", "Ashburn", 39.0438, -77.4874, 16509, "Amazon.com, Inc."),
        new("52.94.236.248", "fls-na.amazon.com", "US", "United States", "Virginia", "Ashburn", 39.0438, -77.4874, 16509, "Amazon.com, Inc."),
        new("140.82.114.25", "alive.github.com", "US", "United States", "Virginia", "Ashburn", 39.0438, -77.4874, 36459, "GitHub, Inc."),
        new("140.82.112.3", "github.com", "US", "United States", "Virginia", "Ashburn", 39.0438, -77.4874, 36459, "GitHub, Inc."),
        new("31.13.71.36", "www.facebook.com", "US", "United States", "Virginia", "Ashburn", 39.0438, -77.4874, 32934, "Meta Platforms, Inc."),
        new("146.75.122.164", "www.nytimes.com", "US", "United States", "Virginia", "Ashburn", 39.0438, -77.4874, 54113, "Fastly, Inc."),
        new("185.199.108.133", "raw.githubusercontent.com", "NL", "Netherlands", "North Holland", "Amsterdam", 52.3676, 4.9041, 54113, "Fastly, Inc."),
        new("157.240.241.63", "scontent-lhr8-1.xx.fbcdn.net", "GB", "United Kingdom", "England", "London", 51.5074, -0.1278, 32934, "Meta Platforms, Inc."),
        new("104.244.42.193", "api.x.com", "US", "United States", "California", "San Jose", 37.3382, -121.8863, 13414, "Twitter Inc."),
        new("198.38.120.130", "ipv4-c084-nyc001-ix.1.oca.nflxvideo.net", "US", "United States", "New York", "New York", 40.7128, -74.006, 2906, "Netflix Streaming Services Inc."),
        new("52.223.198.200", "video-weaver.lax03.hls.ttvnw.net", "US", "United States", "California", "Los Angeles", 34.0522, -118.2437, 46489, "Twitch Interactive Inc."),
        new("77.88.55.88", "yandex.ru", "RU", "Russia", "Moscow", "Moscow", 55.7558, 37.6173, 13238, "YANDEX LLC"),
        new("47.246.48.188", "ae01.alicdn.com", "CN", "China", "Zhejiang", "Hangzhou", 30.2741, 120.1551, 45102, "Alibaba (US) Technology Co., Ltd."),
        new("203.205.254.157", "www.qq.com", "CN", "China", "Guangdong", "Shenzhen", 22.5431, 114.0579, 132203, "Tencent Building, Kejizhongyi Avenue"),
        new("103.102.166.224", "www.wikipedia.org", "SG", "Singapore", "Singapore", "Singapore", 1.3521, 103.8198, 14907, "Wikimedia Foundation Inc."),
        new("185.15.59.224", "upload.wikimedia.org", "NL", "Netherlands", "North Holland", "Amsterdam", 52.3676, 4.9041, 14907, "Wikimedia Foundation Inc."),
        new("1.1.1.1", "one.one.one.one", "AU", "Australia", "New South Wales", "Sydney", -33.8688, 151.2093, 13335, "Cloudflare, Inc."),
        new("200.147.67.142", "www.uol.com.br", "BR", "Brazil", "São Paulo", "São Paulo", -23.5505, -46.6333, 7162, "Universo Online S.A."),
        new("196.25.211.150", "cdn.mweb.co.za", "ZA", "South Africa", "Gauteng", "Johannesburg", -26.2041, 28.0473, 3741, "Dimension Data"),
        new("49.44.79.236", "www.jio.com", "IN", "India", "Maharashtra", "Mumbai", 19.076, 72.8777, 55836, "Reliance Jio Infocomm Limited"),
        new("13.35.20.40", "d3h8z2xbe8fq.cloudfront.net", "FR", "France", "Île-de-France", "Paris", 48.8566, 2.3522, 16509, "Amazon.com, Inc."),
        new("178.250.1.11", "dis.criteo.com", "FR", "France", "Île-de-France", "Paris", 48.8566, 2.3522, 44788, "Criteo SA"),
        new("37.252.171.21", "ib.adnxs.com", "NL", "Netherlands", "North Holland", "Amsterdam", 52.3676, 4.9041, 29990, "AppNexus, Inc"),
        new("194.68.28.16", "ap-gew1.spotify.com", "SE", "Sweden", "Stockholm", "Stockholm", 59.3293, 18.0686, 8403, "Spotify AB"),
        new("35.186.224.47", "spclient.wg.spotify.com", "BE", "Belgium", "Hainaut", "Saint-Ghislain", 50.4497, 3.8188, 396982, "Google LLC"),
        new("17.253.144.10", "swcdn.apple.com", "US", "United States", "California", "Cupertino", 37.3229, -122.0322, 714, "Apple Inc."),
        new("34.120.195.249", "incoming.telemetry.mozilla.org", "US", "United States", "Missouri", "Kansas City", 39.0997, -94.5786, 396982, "Google LLC"),
        new("13.226.2.70", "d1.awsstatic.com", "JP", "Japan", "Tokyo", "Tokyo", 35.6762, 139.6503, 16509, "Amazon.com, Inc."),
        new("211.231.99.250", "www.naver.com", "KR", "South Korea", "Seoul", "Seoul", 37.5665, 126.978, 23576, "NAVER Cloud Corp."),
        new("51.89.10.77", "ns3101077.ip-51-89-10.eu", "GB", "United Kingdom", "England", "London", 51.5074, -0.1278, 16276, "OVH SAS"),
        new("8.8.8.8", "dns.google", "US", "United States", "California", "Mountain View", 37.4056, -122.0775, 15169, "Google LLC"),
        new("192.168.1.1", "router.lan", "", "", "", "", 0, 0, 0, ""),
        new("192.168.1.42", "nas.lan", "", "", "", "", 0, 0, 0, ""),
        new("239.255.255.250", "SSDP multicast", "", "", "", "", 0, 0, 0, ""),
    };

    private static readonly DemoApp[] Apps =
    {
        new("chrome.exe", "Google Chrome", "Google LLC", "Google LLC", "valid", @"C:\Program Files\Google\Chrome\Application\chrome.exe", 10, 0.93,
            new[] { "www.google.com", "rr4---sn-ab5l6nr6.googlevideo.com", "www.youtube.com", "securepubads.g.doubleclick.net", "www.reddit.com",
                    "i.redd.it", "www.amazon.com", "fls-na.amazon.com", "www.facebook.com", "scontent-lhr8-1.xx.fbcdn.net", "api.x.com",
                    "www.nytimes.com", "yandex.ru", "ae01.alicdn.com", "www.qq.com", "www.wikipedia.org", "upload.wikimedia.org",
                    "www.uol.com.br", "cdn.mweb.co.za", "www.jio.com", "d3h8z2xbe8fq.cloudfront.net", "dis.criteo.com", "ib.adnxs.com",
                    "d1.awsstatic.com", "www.naver.com", "video-weaver.lax03.hls.ttvnw.net", "ipv4-c084-nyc001-ix.1.oca.nflxvideo.net" }, 443, Proto.Tcp),
        new("msedge.exe", "Microsoft Edge", "Microsoft Corporation", "Microsoft Corporation", "valid", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", 3, 0.9,
            new[] { "www.bing.com", "www.microsoft.com", "login.microsoftonline.com", "claude.ai" }, 443, Proto.Tcp),
        new("Discord.exe", "Discord", "Discord Inc.", "Discord Inc.", "valid", @"C:\Users\Demo\AppData\Local\Discord\app-1.0.9180\Discord.exe", 3, 0.75,
            new[] { "discord.com", "cdn.discordapp.com", "gateway.discord.gg", "brazil1234.discord.media" }, 443, Proto.Tcp),
        new("Spotify.exe", "Spotify", "Spotify Ltd", "Spotify AB", "valid", @"C:\Users\Demo\AppData\Roaming\Spotify\Spotify.exe", 3, 0.97,
            new[] { "ap-gew1.spotify.com", "spclient.wg.spotify.com" }, 443, Proto.Tcp),
        new("ms-teams.exe", "Microsoft Teams", "Microsoft Corporation", "Microsoft Corporation", "valid", @"C:\Program Files\WindowsApps\MSTeams\ms-teams.exe", 2, 0.6,
            new[] { "teams.microsoft.com", "teams.events.data.microsoft.com", "login.microsoftonline.com" }, 443, Proto.Tcp),
        new("OneDrive.exe", "Microsoft OneDrive", "Microsoft Corporation", "Microsoft Corporation", "valid", @"C:\Program Files\Microsoft OneDrive\OneDrive.exe", 2, 0.35,
            new[] { "onedrive.live.com", "login.microsoftonline.com" }, 443, Proto.Tcp),
        new("steam.exe", "Steam", "Valve Corporation", "Valve Corp.", "valid", @"C:\Program Files (x86)\Steam\steam.exe", 4, 0.99,
            new[] { "cm1-sea1.cm.steampowered.com", "cdn.akamai.steamstatic.com" }, 443, Proto.Tcp),
        new("cs2.exe", "Counter-Strike 2", "Valve", "Valve Corp.", "valid", @"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe", 1.5, 0.55,
            new[] { "sto1.valve.net", "static.100.33.69.159.clients.your-server.de" }, 27015, Proto.Udp),
        new("svchost.exe (wuauserv)", "Windows Update", "Microsoft Corporation", "Microsoft Windows", "valid", @"C:\Windows\System32\svchost.exe", 3, 0.99,
            new[] { "download.windowsupdate.com", "www.microsoft.com" }, 443, Proto.Tcp),
        new("svchost.exe (DiagTrack)", "Connected User Experiences and Telemetry", "Microsoft Corporation", "Microsoft Windows", "valid", @"C:\Windows\System32\svchost.exe", 0.6, 0.2,
            new[] { "v10.events.data.microsoft.com", "settings-win.data.microsoft.com" }, 443, Proto.Tcp),
        new("svchost.exe (Dnscache)", "DNS Client", "Microsoft Corporation", "Microsoft Windows", "valid", @"C:\Windows\System32\svchost.exe", 0.3, 0.6,
            new[] { "router.lan", "one.one.one.one", "dns.google" }, 53, Proto.Udp),
        new("Code.exe", "Visual Studio Code", "Microsoft Corporation", "Microsoft Corporation", "valid", @"C:\Users\Demo\AppData\Local\Programs\Microsoft VS Code\Code.exe", 1, 0.8,
            new[] { "github.com", "alive.github.com", "raw.githubusercontent.com" }, 443, Proto.Tcp),
        new("firefox.exe", "Firefox", "Mozilla Corporation", "Mozilla Corporation", "valid", @"C:\Program Files\Mozilla Firefox\firefox.exe", 1, 0.85,
            new[] { "incoming.telemetry.mozilla.org", "www.wikipedia.org", "swcdn.apple.com" }, 443, Proto.Tcp),
        new("System", "Windows kernel (file sharing, network services)", "Microsoft Corporation", "Microsoft Windows", "valid", "", 1, 0.5,
            new[] { "nas.lan", "SSDP multicast" }, 445, Proto.Tcp),
        new("cloudsync-agent.exe", "CloudSync Backup Agent", "Unknown", null, "unsigned", @"C:\Users\Demo\AppData\Local\CloudSync\cloudsync-agent.exe", 0.8, 0.05,
            new[] { "ns3101077.ip-51-89-10.eu" }, 8443, Proto.Tcp),
    };

    private readonly TrafficEngine _engine;
    private readonly System.Threading.Timer _timer;
    private readonly Random _rng = new(ReadyNetworkWatch.Remote.AppRole.IsCompanion ? 1234 : 42);   // a companion demo shows different traffic
    private readonly Dictionary<string, DemoHost> _byName;
    private readonly Dictionary<string, ProcInfo> _procs = new();
    private readonly Dictionary<(string app, string host), int> _localPorts = new();
    private int _tickNo;
    private static readonly IPAddress LocalIp = IPAddress.Parse("192.168.1.23");
    private static readonly HashSet<string> WorkHosts = new() { "teams.microsoft.com", "teams.events.data.microsoft.com", "login.microsoftonline.com" };

    /// <summary>Which sample network history went over: the office on weekdays 9 to 5, otherwise home Wi-Fi (work apps through the VPN).</summary>
    private static string BackfillNet(DateTimeOffset local, string host) =>
        local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && local.Hour is >= 9 and < 17 ? "ethernet|Office LAN"
        : WorkHosts.Contains(host) ? "vpn|Work VPN" : "wifi|Home-5G";

    public DemoCaptureSource(TrafficEngine engine)
    {
        _engine = engine;
        _byName = Hosts.ToDictionary(h => h.Host);
        int pid = 9000;
        foreach (var h in Hosts)
        {
            if (string.IsNullOrEmpty(h.Cc)) continue;
            engine.PresetHost(IPAddress.Parse(h.Ip), h.Host,
                new GeoInfo { CountryCode = h.Cc, Country = h.Country, Region = h.Region, City = h.City, Lat = h.Lat, Lon = h.Lon },
                new AsnInfo { Number = h.Asn, Org = h.Org });
        }
        foreach (var a in Apps)
        {
            engine.PresetApp(a.Key, a.Desc, a.Company, a.Publisher, a.Sig);
            _procs[a.Key] = new ProcInfo
            {
                Pid = a.Key == "System" ? 4 : pid += 4, Name = a.Key.Split(' ')[0], Path = a.Path.Length > 0 ? a.Path : null,
                AppKey = a.Key, CheckedAt = DateTime.MaxValue,
            };
        }
        foreach (var h in Hosts.Where(h => string.IsNullOrEmpty(h.Cc)))
            engine.Names.LearnForward(IPAddress.Parse(h.Ip), h.Host);
        // Sample networks: work traffic goes over a VPN, everything else over Wi-Fi.
        var work = new HashSet<string>(Hosts.Where(h => WorkHosts.Contains(h.Host)).Select(h => h.Ip));
        engine.NetResolver = (_, remote) => work.Contains(remote.ToString()) ? "vpn|Work VPN" : "wifi|Home-5G";
        ThreadPool.QueueUserWorkItem(_ => Backfill());
        _timer = new System.Threading.Timer(_ => Tick(), null, 500, 250);
    }

    private void Tick()
    {
        try
        {
            _tickNo++;
            double t = _tickNo / 4.0;
            foreach (var a in Apps)
            {
                // Each app has its own slow rhythm, with occasional bursts.
                double phase = Math.Sin(t / (20 + a.Weight * 7) + a.Key.Length) * 0.5 + 0.5;
                if (_rng.NextDouble() > 0.25 + 0.6 * phase) continue;
                var hostName = a.Hosts[(int)Math.Min(a.Hosts.Length - 1, Math.Pow(_rng.NextDouble(), 1.6) * a.Hosts.Length)];
                var h = _byName[hostName];
                double burst = _rng.NextDouble() < 0.04 ? 25 : 1;
                if (a.Key.StartsWith("svchost.exe (wuauserv)") && (t % 300) > 60) burst = 0.02;   // updates come in waves
                if (a.Key == "cloudsync-agent.exe" && (t % 240) < 40) burst = 600;               // periodic large uploads
                double bytes = a.Weight * 6_000 * burst * (0.3 + _rng.NextDouble());
                var recv = (int)(bytes * a.RecvRatio);
                var sent = (int)(bytes * (1 - a.RecvRatio)) + 60;
                var port = a.Port;
                if (a.Key == "chrome.exe" && _rng.NextDouble() < 0.3) { port = 443; }
                var proto = a.Proto;
                if (a.Key == "chrome.exe" && hostName.Contains("googlevideo")) proto = Proto.Udp;   // QUIC
                if (a.Key == "System" && hostName.StartsWith("SSDP")) { proto = Proto.Udp; port = 1900; }
                if (!_localPorts.TryGetValue((a.Key, hostName), out var lport) || _rng.NextDouble() < 0.01)
                {
                    lport = 49152 + _rng.Next(16000);
                    _localPorts[(a.Key, hostName)] = lport;
                    if (proto == Proto.Tcp)
                        _engine.OnConnect(_procs[a.Key], LocalIp, lport, IPAddress.Parse(h.Ip), port, false);
                }
                var proc = _procs[a.Key];
                var remote = IPAddress.Parse(h.Ip);
                _engine.OnTraffic(proc, proto, LocalIp, lport, remote, port, sent, true);
                _engine.OnTraffic(proc, proto, LocalIp, lport, remote, port, recv, false);
            }
            if (_tickNo % 40 == 0)
            {
                // Close a random connection now and then so the "closed" states are visible.
                var k = _localPorts.Keys.ElementAt(_rng.Next(_localPorts.Count));
                if (_byName.TryGetValue(k.host, out var h))
                {
                    var app = Apps.First(x => x.Key == k.app);
                    if (app.Proto == Proto.Tcp)
                        _engine.OnDisconnect(_procs[k.app].Pid, LocalIp, _localPorts[k], IPAddress.Parse(h.Ip), app.Port);
                    _localPorts.Remove(k);
                }
            }
        }
        catch (Exception ex) { Log.Error("Demo tick failed", ex); }
    }

    /// <summary>Seven days of plausible history so the reports have something to show.</summary>
    private void Backfill()
    {
        try
        {
            bool traffic = _engine.Store.GetMeta("demo_backfilled") != "1", nets = _engine.Store.GetMeta("demo_net_backfilled") != "1";
            if (!traffic && !nets) return;
            var rng = new Random(7);
            var rows = new List<TrafficRow>();
            var netRows = new Dictionary<(long hour, string net), long[]>();
            long nowMin = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
            for (long m = nowMin - 7 * 1440; m < nowMin - 2; m += 10)
            {
                var local = DateTimeOffset.FromUnixTimeSeconds(m * 60).ToLocalTime();
                double hour = local.Hour + local.Minute / 60.0;
                double diurnal = 0.08 + Math.Max(0, Math.Sin((hour - 7) / 16 * Math.PI)) * (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 1.4 : 1.0);
                if (hour >= 19 && hour <= 23) diurnal *= 1.6;
                foreach (var a in Apps)
                {
                    if (rng.NextDouble() > 0.45) continue;
                    int n = 1 + rng.Next(Math.Min(3, a.Hosts.Length));
                    for (int i = 0; i < n; i++)
                    {
                        var h = _byName[a.Hosts[rng.Next(a.Hosts.Length)]];
                        double bytes = a.Weight * 9_000_000 * diurnal * (0.2 + rng.NextDouble()) * (rng.NextDouble() < 0.03 ? 8 : 1);
                        if (a.Key.Contains("wuauserv") && rng.NextDouble() > 0.05) bytes *= 0.02;
                        var proto = a.Proto == Proto.Udp || h.Host.Contains("googlevideo") ? 17 : 6;
                        rows.Add(new TrafficRow(m, a.Key, h.Ip, a.Port, proto, (long)(bytes * (1 - a.RecvRatio)), (long)(bytes * a.RecvRatio), 1 + rng.Next(4)));
                        var nk = (m / 60, BackfillNet(local, h.Host));
                        if (!netRows.TryGetValue(nk, out var nv)) netRows[nk] = nv = new long[2];
                        nv[0] += (long)(bytes * (1 - a.RecvRatio)); nv[1] += (long)(bytes * a.RecvRatio);
                    }
                }
            }
            var hosts = Hosts.Select(h => new HostRecord
            {
                Ip = h.Ip, Host = h.Host, Org = h.Org.Length > 0 ? h.Org : null, Asn = h.Asn, Cc = h.Cc.Length > 0 ? h.Cc : null,
                Country = h.Country.Length > 0 ? h.Country : null, Region = h.Region, City = h.City,
                Lat = h.Cc.Length > 0 ? h.Lat : null, Lon = h.Cc.Length > 0 ? h.Lon : null,
                Category = Classifier.Categorize(h.Host, h.Org, NetUtil.Classify(IPAddress.Parse(h.Ip))).category,
                Service = Classifier.Categorize(h.Host, h.Org, NetUtil.Classify(IPAddress.Parse(h.Ip))).label,
                Kind = NetUtil.KindName(NetUtil.Classify(IPAddress.Parse(h.Ip))),
                First = (nowMin - 7 * 1440) * 60_000, Last = nowMin * 60_000,
            }).ToList();
            var apps = Apps.Select(a => new AppRecord
            {
                Key = a.Key, Name = a.Key.Split(' ')[0], Path = a.Path, Description = a.Desc, Company = a.Company,
                Publisher = a.Publisher, Signature = a.Sig, First = (nowMin - 7 * 1440) * 60_000, Last = nowMin * 60_000,
            }).ToList();
            var netList = nets ? netRows.Select(kv => (kv.Key.hour, kv.Key.net, kv.Value[0], kv.Value[1])).ToList() : null;
            if (traffic) _engine.Store.Write(rows, hosts, apps, netList);
            else _engine.Store.Write(new(), new(), new(), netList);
            foreach (var cc in Hosts.Select(h => h.Cc).Where(c => c.Length > 0).Distinct())
                _engine.Store.MarkCountry(cc, (nowMin - 7 * 1440) * 60_000);
            _engine.Store.SetMeta("demo_backfilled", "1");
            _engine.Store.SetMeta("demo_net_backfilled", "1");
            Log.Info($"Demo backfill wrote {rows.Count} rows");
        }
        catch (Exception ex) { Log.Error("Demo backfill failed", ex); }
    }

    public void Dispose() => _timer.Dispose();
}
