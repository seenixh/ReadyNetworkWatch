using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Enrichment;

/// <summary>Port → service names, and host/organisation → category + friendly label.</summary>
public static class Classifier
{
    private static readonly Dictionary<int, string> TcpPorts = new()
    {
        [20] = "FTP data", [21] = "FTP", [22] = "SSH", [23] = "Telnet", [25] = "SMTP", [53] = "DNS",
        [80] = "HTTP", [88] = "Kerberos", [110] = "POP3", [119] = "NNTP", [123] = "NTP", [135] = "RPC",
        [139] = "NetBIOS", [143] = "IMAP", [389] = "LDAP", [443] = "HTTPS", [445] = "SMB", [465] = "SMTPS",
        [587] = "SMTP submit", [636] = "LDAPS", [853] = "DNS over TLS", [993] = "IMAPS", [995] = "POP3S",
        [1194] = "OpenVPN", [1433] = "SQL Server", [1723] = "PPTP VPN", [1883] = "MQTT", [2049] = "NFS",
        [3074] = "Xbox Live", [3306] = "MySQL", [3389] = "Remote Desktop", [3478] = "STUN/TURN",
        [5060] = "SIP", [5061] = "SIP TLS", [5222] = "XMPP", [5223] = "Apple Push", [5228] = "Google Push",
        [5432] = "PostgreSQL", [5900] = "VNC", [5938] = "TeamViewer", [6379] = "Redis", [6881] = "BitTorrent",
        [7680] = "Delivery Optimization", [8080] = "HTTP alt", [8443] = "HTTPS alt", [8883] = "MQTT TLS",
        [9418] = "Git", [27017] = "MongoDB", [27036] = "Steam", [4070] = "Spotify Connect",
    };

    private static readonly Dictionary<int, string> UdpPorts = new()
    {
        [53] = "DNS", [67] = "DHCP", [68] = "DHCP", [69] = "TFTP", [123] = "NTP", [137] = "NetBIOS",
        [138] = "NetBIOS", [161] = "SNMP", [443] = "QUIC (HTTP/3)", [500] = "IPsec IKE", [514] = "Syslog",
        [1194] = "OpenVPN", [1900] = "SSDP/UPnP", [3074] = "Xbox Live", [3478] = "STUN/TURN",
        [3479] = "STUN/TURN", [3480] = "STUN/TURN", [3702] = "WS-Discovery", [4500] = "IPsec NAT-T",
        [5353] = "mDNS", [5355] = "LLMNR", [7680] = "Delivery Optimization", [19302] = "Google STUN",
        [27015] = "Steam game", [51820] = "WireGuard", [8801] = "Zoom", [8802] = "Zoom",
    };

    public static string ServiceName(Proto proto, int port)
    {
        var map = proto == Proto.Tcp ? TcpPorts : UdpPorts;
        if (map.TryGetValue(port, out var s)) return s;
        if (proto == Proto.Udp && port >= 50000 && port <= 59999) return "Real-time media";
        if (proto == Proto.Udp && port >= 27000 && port <= 27100) return "Steam game";
        return port < 1024 ? $"{proto} {port}" : $"{proto} {port}";
    }

    // (suffix, category, label). First match wins, so specific entries come before broad ones.
    private static readonly (string suffix, string cat, string label)[] HostRules =
    {
        // Ads & tracking
        ("doubleclick.net", "Ads & tracking", "Google Ads"), ("googlesyndication.com", "Ads & tracking", "Google Ads"),
        ("googleadservices.com", "Ads & tracking", "Google Ads"), ("google-analytics.com", "Ads & tracking", "Google Analytics"),
        ("googletagmanager.com", "Ads & tracking", "Google Tag Manager"), ("googletagservices.com", "Ads & tracking", "Google Ads"),
        ("adnxs.com", "Ads & tracking", "Xandr"), ("adsrvr.org", "Ads & tracking", "The Trade Desk"),
        ("criteo.com", "Ads & tracking", "Criteo"), ("criteo.net", "Ads & tracking", "Criteo"),
        ("taboola.com", "Ads & tracking", "Taboola"), ("outbrain.com", "Ads & tracking", "Outbrain"),
        ("scorecardresearch.com", "Ads & tracking", "Comscore"), ("quantserve.com", "Ads & tracking", "Quantcast"),
        ("amazon-adsystem.com", "Ads & tracking", "Amazon Ads"), ("moatads.com", "Ads & tracking", "Moat"),
        ("rubiconproject.com", "Ads & tracking", "Magnite"), ("pubmatic.com", "Ads & tracking", "PubMatic"),
        ("openx.net", "Ads & tracking", "OpenX"), ("casalemedia.com", "Ads & tracking", "Index Exchange"),
        ("hotjar.com", "Ads & tracking", "Hotjar"), ("mixpanel.com", "Ads & tracking", "Mixpanel"),
        ("segment.io", "Ads & tracking", "Segment"), ("segment.com", "Ads & tracking", "Segment"),
        ("amplitude.com", "Ads & tracking", "Amplitude"), ("branch.io", "Ads & tracking", "Branch"),
        ("appsflyer.com", "Ads & tracking", "AppsFlyer"), ("adjust.com", "Ads & tracking", "Adjust"),
        ("bing.com/ads", "Ads & tracking", "Microsoft Ads"), ("clarity.ms", "Ads & tracking", "Microsoft Clarity"),
        ("demdex.net", "Ads & tracking", "Adobe Audience"), ("omtrdc.net", "Ads & tracking", "Adobe Analytics"),
        ("2o7.net", "Ads & tracking", "Adobe Analytics"), ("newrelic.com", "Telemetry", "New Relic"),
        ("nr-data.net", "Telemetry", "New Relic"), ("sentry.io", "Telemetry", "Sentry"),
        ("datadoghq.com", "Telemetry", "Datadog"), ("bugsnag.com", "Telemetry", "Bugsnag"),
        ("app-measurement.com", "Ads & tracking", "Firebase Analytics"), ("facebook.net", "Ads & tracking", "Meta Pixel"),
        // Telemetry
        ("events.data.microsoft.com", "Telemetry", "Microsoft telemetry"), ("vortex.data.microsoft.com", "Telemetry", "Microsoft telemetry"),
        ("telemetry.microsoft.com", "Telemetry", "Microsoft telemetry"), ("watson.microsoft.com", "Telemetry", "Windows Error Reporting"),
        ("settings-win.data.microsoft.com", "Telemetry", "Windows settings"), ("browser.events.data.msn.com", "Telemetry", "Edge telemetry"),
        ("telemetry.mozilla.org", "Telemetry", "Firefox telemetry"), ("incoming.telemetry.mozilla.org", "Telemetry", "Firefox telemetry"),
        ("nvidia.com", "Software & updates", "NVIDIA"),
        // Software updates
        ("windowsupdate.com", "Software & updates", "Windows Update"), ("update.microsoft.com", "Software & updates", "Windows Update"),
        ("delivery.mp.microsoft.com", "Software & updates", "Windows Update"), ("dl.delivery.mp.microsoft.com", "Software & updates", "Windows Update"),
        ("officecdn.microsoft.com", "Software & updates", "Office updates"), ("msedge.net", "Software & updates", "Microsoft CDN"),
        ("gvt1.com", "Software & updates", "Google updates"), ("update.googleapis.com", "Software & updates", "Google updates"),
        ("download.mozilla.org", "Software & updates", "Mozilla updates"), ("swcdn.apple.com", "Software & updates", "Apple updates"),
        ("steamcontent.com", "Gaming", "Steam downloads"), ("steamstatic.com", "Gaming", "Steam"),
        // Security
        ("wdcp.microsoft.com", "Security", "Microsoft Defender"), ("smartscreen.microsoft.com", "Security", "SmartScreen"),
        ("smartscreen-prod.microsoft.com", "Security", "SmartScreen"), ("ocsp.digicert.com", "Security", "Certificate check"),
        ("ocsp.pki.goog", "Security", "Certificate check"), ("crl.microsoft.com", "Security", "Certificate check"),
        ("ocsp.msocsp.com", "Security", "Certificate check"), ("ctldl.windowsupdate.com", "Security", "Certificate trust list"),
        ("lencr.org", "Security", "Let's Encrypt"), ("sectigo.com", "Security", "Certificate check"),
        ("malwarebytes.com", "Security", "Malwarebytes"), ("avast.com", "Security", "Avast"), ("avg.com", "Security", "AVG"),
        ("bitdefender.net", "Security", "Bitdefender"), ("kaspersky.com", "Security", "Kaspersky"),
        // Streaming & media
        ("googlevideo.com", "Streaming", "YouTube"), ("youtube.com", "Streaming", "YouTube"), ("ytimg.com", "Streaming", "YouTube"),
        ("nflxvideo.net", "Streaming", "Netflix"), ("netflix.com", "Streaming", "Netflix"), ("nflxso.net", "Streaming", "Netflix"),
        ("spotify.com", "Streaming", "Spotify"), ("scdn.co", "Streaming", "Spotify"), ("spotifycdn.com", "Streaming", "Spotify"),
        ("twitch.tv", "Streaming", "Twitch"), ("ttvnw.net", "Streaming", "Twitch"), ("jtvnw.net", "Streaming", "Twitch"),
        ("disneyplus.com", "Streaming", "Disney+"), ("dssott.com", "Streaming", "Disney+"), ("hulu.com", "Streaming", "Hulu"),
        ("aiv-cdn.net", "Streaming", "Prime Video"), ("primevideo.com", "Streaming", "Prime Video"),
        ("hbomax.com", "Streaming", "Max"), ("max.com", "Streaming", "Max"), ("soundcloud.com", "Streaming", "SoundCloud"),
        ("pandora.com", "Streaming", "Pandora"), ("deezer.com", "Streaming", "Deezer"), ("vimeo.com", "Streaming", "Vimeo"),
        ("vimeocdn.com", "Streaming", "Vimeo"), ("plex.tv", "Streaming", "Plex"), ("plex.direct", "Streaming", "Plex"),
        // Social
        ("facebook.com", "Social", "Facebook"), ("fbcdn.net", "Social", "Facebook"), ("instagram.com", "Social", "Instagram"),
        ("cdninstagram.com", "Social", "Instagram"), ("whatsapp.net", "Communication", "WhatsApp"), ("whatsapp.com", "Communication", "WhatsApp"),
        ("twitter.com", "Social", "X / Twitter"), ("x.com", "Social", "X / Twitter"), ("twimg.com", "Social", "X / Twitter"),
        ("tiktok.com", "Social", "TikTok"), ("tiktokcdn.com", "Social", "TikTok"), ("byteoversea.com", "Social", "TikTok"),
        ("reddit.com", "Social", "Reddit"), ("redd.it", "Social", "Reddit"), ("redditmedia.com", "Social", "Reddit"),
        ("redditstatic.com", "Social", "Reddit"), ("linkedin.com", "Social", "LinkedIn"), ("licdn.com", "Social", "LinkedIn"),
        ("pinterest.com", "Social", "Pinterest"), ("pinimg.com", "Social", "Pinterest"), ("snapchat.com", "Social", "Snapchat"),
        ("threads.net", "Social", "Threads"), ("bsky.app", "Social", "Bluesky"), ("tumblr.com", "Social", "Tumblr"),
        // Communication
        ("discord.com", "Communication", "Discord"), ("discord.gg", "Communication", "Discord"), ("discordapp.com", "Communication", "Discord"),
        ("discordapp.net", "Communication", "Discord"), ("discord.media", "Communication", "Discord voice"),
        ("teams.microsoft.com", "Communication", "Microsoft Teams"), ("teams.live.com", "Communication", "Microsoft Teams"),
        ("skype.com", "Communication", "Skype"), ("zoom.us", "Communication", "Zoom"), ("slack.com", "Communication", "Slack"),
        ("slack-edge.com", "Communication", "Slack"), ("telegram.org", "Communication", "Telegram"), ("signal.org", "Communication", "Signal"),
        ("webex.com", "Communication", "Webex"), ("gmail.com", "Communication", "Gmail"), ("mail.google.com", "Communication", "Gmail"),
        ("outlook.office365.com", "Communication", "Outlook"), ("outlook.office.com", "Communication", "Outlook"),
        ("outlook.live.com", "Communication", "Outlook"),
        // Gaming
        ("steampowered.com", "Gaming", "Steam"), ("steamcommunity.com", "Gaming", "Steam"), ("valvesoftware.com", "Gaming", "Valve"),
        ("epicgames.com", "Gaming", "Epic Games"), ("epicgames.dev", "Gaming", "Epic Games"), ("unrealengine.com", "Gaming", "Epic Games"),
        ("xboxlive.com", "Gaming", "Xbox Live"), ("xbox.com", "Gaming", "Xbox"), ("playstation.net", "Gaming", "PlayStation"),
        ("riotgames.com", "Gaming", "Riot Games"), ("battle.net", "Gaming", "Battle.net"), ("blizzard.com", "Gaming", "Blizzard"),
        ("ea.com", "Gaming", "EA"), ("origin.com", "Gaming", "EA"), ("ubisoft.com", "Gaming", "Ubisoft"), ("ubi.com", "Gaming", "Ubisoft"),
        ("roblox.com", "Gaming", "Roblox"), ("rbxcdn.com", "Gaming", "Roblox"), ("minecraft.net", "Gaming", "Minecraft"),
        ("mojang.com", "Gaming", "Minecraft"), ("gog.com", "Gaming", "GOG"),
        // Productivity / cloud storage
        ("onedrive.com", "Cloud storage", "OneDrive"), ("onedrive.live.com", "Cloud storage", "OneDrive"),
        ("sharepoint.com", "Cloud storage", "SharePoint"), ("dropbox.com", "Cloud storage", "Dropbox"),
        ("dropboxapi.com", "Cloud storage", "Dropbox"), ("drive.google.com", "Cloud storage", "Google Drive"),
        ("box.com", "Cloud storage", "Box"), ("icloud.com", "Cloud storage", "iCloud"), ("mega.nz", "Cloud storage", "MEGA"),
        ("office.com", "Productivity", "Microsoft 365"), ("office.net", "Productivity", "Microsoft 365"),
        ("office365.com", "Productivity", "Microsoft 365"), ("live.com", "Productivity", "Microsoft account"),
        ("notion.so", "Productivity", "Notion"), ("atlassian.net", "Productivity", "Atlassian"), ("figma.com", "Productivity", "Figma"),
        // AI
        ("openai.com", "AI services", "OpenAI"), ("chatgpt.com", "AI services", "ChatGPT"), ("anthropic.com", "AI services", "Anthropic"),
        ("claude.ai", "AI services", "Claude"), ("gemini.google.com", "AI services", "Gemini"), ("copilot.microsoft.com", "AI services", "Copilot"),
        ("perplexity.ai", "AI services", "Perplexity"),
        // Developer
        ("github.com", "Developer", "GitHub"), ("githubusercontent.com", "Developer", "GitHub"), ("github.io", "Developer", "GitHub Pages"),
        ("gitlab.com", "Developer", "GitLab"), ("npmjs.org", "Developer", "npm"), ("nuget.org", "Developer", "NuGet"),
        ("pypi.org", "Developer", "PyPI"), ("pythonhosted.org", "Developer", "PyPI"), ("docker.io", "Developer", "Docker Hub"),
        ("docker.com", "Developer", "Docker"), ("visualstudio.com", "Developer", "Visual Studio"), ("vscode-cdn.net", "Developer", "VS Code"),
        ("stackoverflow.com", "Developer", "Stack Overflow"), ("jsdelivr.net", "CDN", "jsDelivr"), ("unpkg.com", "CDN", "unpkg"),
        // Search & portals
        ("google.com", "Search & web", "Google"), ("gstatic.com", "Search & web", "Google"), ("googleapis.com", "Cloud", "Google APIs"),
        ("googleusercontent.com", "Cloud", "Google Cloud"), ("bing.com", "Search & web", "Bing"), ("bing.net", "Search & web", "Bing"),
        ("duckduckgo.com", "Search & web", "DuckDuckGo"), ("yahoo.com", "Search & web", "Yahoo"), ("yandex.ru", "Search & web", "Yandex"),
        ("yandex.net", "Search & web", "Yandex"), ("baidu.com", "Search & web", "Baidu"), ("msn.com", "News", "MSN"),
        ("wikipedia.org", "Search & web", "Wikipedia"), ("wikimedia.org", "Search & web", "Wikipedia"),
        // Shopping
        ("amazon.com", "Shopping", "Amazon"), ("media-amazon.com", "Shopping", "Amazon"), ("ssl-images-amazon.com", "Shopping", "Amazon"),
        ("ebay.com", "Shopping", "eBay"), ("ebayimg.com", "Shopping", "eBay"), ("aliexpress.com", "Shopping", "AliExpress"),
        ("temu.com", "Shopping", "Temu"), ("walmart.com", "Shopping", "Walmart"), ("etsy.com", "Shopping", "Etsy"),
        ("shopify.com", "Shopping", "Shopify"), ("paypal.com", "Finance", "PayPal"), ("stripe.com", "Finance", "Stripe"),
        // News
        ("nytimes.com", "News", "New York Times"), ("bbc.co.uk", "News", "BBC"), ("bbc.com", "News", "BBC"), ("cnn.com", "News", "CNN"),
        ("theguardian.com", "News", "The Guardian"), ("reuters.com", "News", "Reuters"), ("apnews.com", "News", "AP News"),
        // CDNs (broad, last)
        ("cloudflare.com", "CDN", "Cloudflare"), ("cloudflare-dns.com", "DNS", "Cloudflare DNS"), ("one.one.one.one", "DNS", "Cloudflare DNS"),
        ("dns.google", "DNS", "Google DNS"), ("akamaiedge.net", "CDN", "Akamai"), ("akamaitechnologies.com", "CDN", "Akamai"),
        ("akamaized.net", "CDN", "Akamai"), ("akamai.net", "CDN", "Akamai"), ("edgekey.net", "CDN", "Akamai"), ("edgesuite.net", "CDN", "Akamai"),
        ("fastly.net", "CDN", "Fastly"), ("fastlylb.net", "CDN", "Fastly"), ("cloudfront.net", "CDN", "Amazon CloudFront"),
        ("azureedge.net", "CDN", "Azure CDN"), ("azurefd.net", "CDN", "Azure Front Door"), ("edgecastcdn.net", "CDN", "Edgio"),
        ("1e100.net", "Search & web", "Google"), ("amazonaws.com", "Cloud", "Amazon Web Services"), ("azure.com", "Cloud", "Microsoft Azure"),
        ("cloudapp.net", "Cloud", "Microsoft Azure"), ("trafficmanager.net", "Cloud", "Microsoft Azure"), ("windows.net", "Cloud", "Microsoft Azure"),
        ("microsoft.com", "Microsoft", "Microsoft"), ("windows.com", "Microsoft", "Microsoft"), ("msftconnecttest.com", "Microsoft", "Connectivity check"),
        ("microsoftonline.com", "Microsoft", "Microsoft sign-in"), ("msauth.net", "Microsoft", "Microsoft sign-in"),
        ("apple.com", "Apple", "Apple"), ("icloud-content.com", "Cloud storage", "iCloud"), ("mzstatic.com", "Apple", "Apple"),
        ("adobe.com", "Productivity", "Adobe"), ("adobe.io", "Productivity", "Adobe"),
    };

    // ASN organisation substrings (upper-case) → (category, label). Used when no host rule matched.
    private static readonly (string needle, string cat, string label)[] OrgRules =
    {
        ("CLOUDFLARE", "CDN", "Cloudflare"), ("AKAMAI", "CDN", "Akamai"), ("FASTLY", "CDN", "Fastly"),
        ("EDGECAST", "CDN", "Edgio"), ("LIMELIGHT", "CDN", "Edgio"), ("STACKPATH", "CDN", "StackPath"),
        ("BUNNY", "CDN", "Bunny CDN"), ("CDN77", "CDN", "CDN77"), ("INCAPSULA", "CDN", "Imperva"),
        ("AMAZON", "Cloud", "Amazon Web Services"), ("MICROSOFT", "Microsoft", "Microsoft"), ("GOOGLE", "Search & web", "Google"),
        ("FACEBOOK", "Social", "Meta"), ("META PLATFORMS", "Social", "Meta"), ("NETFLIX", "Streaming", "Netflix"),
        ("SPOTIFY", "Streaming", "Spotify"), ("VALVE", "Gaming", "Valve / Steam"), ("RIOT", "Gaming", "Riot Games"),
        ("BLIZZARD", "Gaming", "Blizzard"), ("ELECTRONIC ARTS", "Gaming", "EA"), ("APPLE", "Apple", "Apple"),
        ("ORACLE", "Cloud", "Oracle Cloud"), ("DIGITALOCEAN", "Cloud", "DigitalOcean"), ("LINODE", "Cloud", "Akamai Linode"),
        ("OVH", "Cloud", "OVHcloud"), ("HETZNER", "Cloud", "Hetzner"), ("ALIBABA", "Cloud", "Alibaba Cloud"),
        ("TENCENT", "Cloud", "Tencent Cloud"), ("SCALEWAY", "Cloud", "Scaleway"), ("VULTR", "Cloud", "Vultr"),
        ("CHOOPA", "Cloud", "Vultr"), ("IBM", "Cloud", "IBM Cloud"), ("SALESFORCE", "Productivity", "Salesforce"),
        ("ZOOM", "Communication", "Zoom"), ("DISCORD", "Communication", "Discord"), ("TWITTER", "Social", "X / Twitter"),
        ("BYTEDANCE", "Social", "TikTok"), ("TIKTOK", "Social", "TikTok"), ("GITHUB", "Developer", "GitHub"),
        ("YANDEX", "Search & web", "Yandex"), ("BAIDU", "Search & web", "Baidu"), ("WIKIMEDIA", "Search & web", "Wikipedia"),
    };

    public static (string category, string? label) Categorize(string? host, string? org, AddrKind kind)
    {
        if (kind is AddrKind.Private or AddrKind.LinkLocal) return ("Local network", "Local network");
        if (kind == AddrKind.Multicast) return ("Local network", "Multicast / broadcast");
        if (kind == AddrKind.Loopback) return ("This computer", "Loopback");

        if (!string.IsNullOrEmpty(host))
        {
            var h = host.ToLowerInvariant().TrimEnd('.');
            foreach (var (suffix, cat, label) in HostRules)
                if (h == suffix || h.EndsWith("." + suffix, StringComparison.Ordinal))
                    return (cat, label);
        }
        if (!string.IsNullOrEmpty(org))
        {
            var o = org.ToUpperInvariant();
            foreach (var (needle, cat, label) in OrgRules)
                if (o.Contains(needle, StringComparison.Ordinal)) return (cat, label);
            return ("Other", PrettyOrg(org));
        }
        return ("Other", null);
    }

    public static string PrettyOrg(string org)
    {
        // "GOOGLE-CLOUD-PLATFORM" / "Comcast Cable Communications, LLC" → tidy capitalisation.
        var s = org.Trim();
        if (s.Length > 2 && s == s.ToUpperInvariant() && s.Any(char.IsLetter))
        {
            s = s.Replace('-', ' ').Replace('_', ' ');
            s = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s.ToLowerInvariant());
        }
        return s;
    }

    private static readonly HashSet<string> TwoLevelTlds = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk", "com.au", "net.au", "org.au", "co.nz", "co.jp", "ne.jp", "or.jp",
        "com.br", "com.cn", "net.cn", "com.mx", "co.in", "co.kr", "com.tr", "com.tw", "co.za", "com.sg", "com.hk",
        "com.ar", "co.il", "com.ua", "co.id", "com.my", "com.ph", "com.vn", "com.pl", "com.es", "com.sa",
    };

    /// <summary>"r3---sn-abc.googlevideo.com" → "googlevideo.com"; "news.bbc.co.uk" → "bbc.co.uk".</summary>
    public static string? RegisteredDomain(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (System.Net.IPAddress.TryParse(h, out _)) return null;
        var parts = h.Split('.');
        if (parts.Length <= 2) return h;
        var last2 = parts[^2] + "." + parts[^1];
        if (TwoLevelTlds.Contains(last2) && parts.Length >= 3) return parts[^3] + "." + last2;
        return last2;
    }
}
