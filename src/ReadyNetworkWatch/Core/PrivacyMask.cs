using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ReadyNetworkWatch.Core;

/// <summary>
/// Keeps personal details out of the log and the saved log file. Applied to every line as it is written, and again when
/// the logs are saved. This app sees more than most, so besides names, accounts, email and IP addresses and home folders
/// it hides the names of PCs and networks, which servers the PC talks to, locations, hardware addresses, keys and IDs.
/// Tags such as &lt;pc-1a2b&gt; come from a key only this PC has: the same name always gets the same tag, so a log still
/// shows which lines are about the same PC, but the name can't be worked out from the tag.
/// </summary>
public static partial class PrivacyMask
{
    public const string User = "<user>", ThisPc = "<this-pc>", Id = "<id>", Mac = "<mac>", Location = "<location>", FileMark = "<file>";

    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
    private static Regex? _namesRegex;
    private static readonly byte[] Key = MachineKey();

    /// <summary>Everyday words that say nothing about anyone: a PC called "Desktop" mustn't take that word out of every line.</summary>
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "users", "admin", "administrator", "administrators", "guest", "owner", "system", "default", "public", "root",
        "workgroup", "localhost", "local", "localdomain", "lan", "home", "pc", "this-pc", "this pc", "another pc", "server", "servers",
        "windows", "desktop", "laptop", "test", "none", "unknown", "microsoft", "nt authority", "everyone", "service", "name", "domain",
        "account", "email", "location", "file", "mac", "id", "ip", "network", "networks", "unknown network", "unidentified network",
        "ethernet", "wi-fi", "wifi", "wlan", "vpn", "internet", "router", "ready", "watch", "ready network watch", "readynetworkwatch",
        "companion", "engine", "ui", "capture", "log", "logs", "info", "warn", "error", "failed", "version", "app", "update", "setup",
        "the", "and", "for", "not", "was", "with", "from", "office", "custom location",
    };

    /// <summary>The servers the app itself uses. Every other server's name is masked: it can say where someone goes, or lives.</summary>
    private static readonly string[] OwnHosts =
    {
        "github.com", "githubusercontent.com", "db-ip.com", "spamhaus.org", "abuse.ch", "measurementlab.net", "api.ipify.org",
        "microsoft.com", "localhost",
    };

    static PrivacyMask()
    {
        AddName(Environment.UserName, User);
        AddName(Environment.MachineName, ThisPc);
        try
        {
            var domain = Environment.UserDomainName;
            if (!domain.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) AddName(domain, Tag("domain", domain));
            using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            foreach (var value in new[] { "RegisteredOwner", "RegisteredOrganization" })
                if (nt?.GetValue(value) is string s) AddName(s, Tag("name", s));
        }
        catch { /* not readable: nothing to add */ }
    }

    // ------------------------------------------------------------------ names the app knows

    /// <summary>Another PC's name or address, wherever it turns up later (an error message, for example).</summary>
    public static void AddPc(string? name)
    {
        name = name?.Trim().TrimStart('\\');
        if (string.IsNullOrEmpty(name) || IPAddress.TryParse(name, out _)) return;          // addresses are masked anyway
        AddName(name, Tag("pc", name));
        if (name.IndexOf('.') is > 0 and var dot) AddName(name[..dot], Tag("pc", name[..dot]));   // "office.lan"
    }

    /// <summary>A Wi-Fi or Windows network name: it can tell where someone lives. Windows' own "Network 2" stays.</summary>
    public static void AddNetwork(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || PlainNetworkRegex().IsMatch(name)) return;
        AddName(name, Tag("network", name));
    }

    /// <summary>The place set as this PC's location: "City, Country".</summary>
    public static void AddLocation(string? label)
    {
        AddName(label, Location);
        AddName(label?.Split(',')[0], Location);
    }

    /// <summary>A name masked as <paramref name="tag"/> wherever it appears as a whole word.</summary>
    public static void AddName(string? name, string tag)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length < 2 || Generic.Contains(name) || !name.Any(char.IsLetter)) return;
        lock (Gate)
        {
            if (Names.TryAdd(name, tag)) _namesRegex = null;
        }
    }

    /// <summary>
    /// The tag for a PC's name or address, for log lines about it: right even for names too short or common to look for.
    /// </summary>
    public static string Pc(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) return "a PC";
        if (IPAddress.TryParse(name, out var ip)) return IPAddress.IsLoopback(ip) ? name : Tag("ip", name.Split('%')[0]);
        AddPc(name);
        return Tag("pc", name);
    }

    /// <summary>A short tag for a value: the same value always gets the same tag on this PC.</summary>
    public static string Tag(string kind, string? value)
    {
        var mac = HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes((value ?? "").Trim().ToUpperInvariant()));
        return $"<{kind}-{Convert.ToHexString(mac, 0, 2).ToLowerInvariant()}>";
    }

    // ------------------------------------------------------------------ masking

    /// <summary>The text with personal details replaced, a line at a time.</summary>
    public static string Mask(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        if (!text.Contains('\n')) return MaskLine(text);
        var sb = new StringBuilder(text.Length + 64);
        int at = 0;
        while (at < text.Length)
        {
            int end = text.IndexOf('\n', at), next = end < 0 ? text.Length : end + 1;
            int stop = end < 0 ? text.Length : end > at && text[end - 1] == '\r' ? end - 1 : end;
            sb.Append(MaskLine(text[at..stop])).Append(text, stop, next - stop);
            at = next;
        }
        return sb.ToString();
    }

    private static string MaskLine(string s)
    {
        if (s.Length == 0) return s;
        try
        {
            s = EmailRegex().Replace(s, m => Tag("email", m.Value));
            s = UrlRegex().Replace(s, MaskUrl);
            s = HostPortRegex().Replace(s, m => $"({MaskHost(m.Groups["host"].Value)}:{m.Groups["port"].Value})");
            s = TestServerRegex().Replace(s, m => Tag("server", m.Value));
            s = HomeFolderRegex().Replace(s, MaskHome);
            s = QuotedPathRegex().Replace(s, MaskQuotedPath);
            s = ProgramPathRegex().Replace(s, m => IsOwnPath(m.Value) ? m.Value : FileMark + ExtensionRegex().Match(m.Value).Value);
            s = MacRegex().Replace(s, Mac);
            s = IdRegex().Replace(s, Id);
            s = CoordinatesRegex().Replace(s, Location);
            s = IPv4Regex().Replace(s, m => KeepAddress(m.Value) ? m.Value : Tag("ip", m.Value));
            s = IPv6Regex().Replace(s, m => KeepAddress(m.Value) ? m.Value : Tag("ip", m.Value.Split('%')[0]));
            return NamesRegex()?.Replace(s, m => Lookup(m.Value)) ?? s;
        }
        catch
        {
            // Never write what couldn't be checked, but keep the fact that there was a line.
            return "(a line that couldn't be checked for personal details was left out)";
        }
    }

    private static bool IsOwnHost(string host) =>
        OwnHosts.Any(o => host.Equals(o, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + o, StringComparison.OrdinalIgnoreCase));

    private static string MaskHost(string host)
    {
        if (IsOwnHost(host)) return host;
        if (IPAddress.TryParse(host.Trim('[', ']'), out _)) return host;                    // masked as an address further on
        lock (Gate) if (Names.TryGetValue(host, out var known)) return known;
        return Tag("server", host);
    }

    /// <summary>Own servers and addresses keep their path; other servers lose name and path. Never a query (it can hold a key).</summary>
    private static string MaskUrl(Match m)
    {
        var url = m.Value.TrimEnd('.', ',', ';', ':');                                      // the sentence's, not the address's
        var after = m.Value[url.Length..];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Host.Length == 0) return "<address>" + after;
        var port = u.IsDefaultPort ? "" : ":" + u.Port;
        bool keepPath = IsOwnHost(u.Host) || u.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;
        var path = u.AbsolutePath.Length <= 1 ? "" : keepPath ? u.AbsolutePath : "/…";
        return $"{u.Scheme}://{MaskHost(u.Host)}{port}{path}{(u.Query.Length > 1 ? "?…" : "")}{after}";
    }

    /// <summary>The app's own data folder keeps its path without the name; anything else in a home folder keeps only the file's kind.</summary>
    private static string MaskHome(Match m)
    {
        var rest = m.Groups["rest"].Value;
        var head = m.Groups["pre"].Value + User;
        if (rest.Length == 0 || OwnDataRegex().IsMatch(rest)) return head + rest;
        var ext = ExtensionRegex().Match(rest).Value;
        return head + @"\…" + (ext.Length > 0 ? @"\*" + ext : "");
    }

    /// <summary>A file named in an error message, unless it is the app's own or Windows'.</summary>
    private static string MaskQuotedPath(Match m)
    {
        var path = m.Groups["path"].Value;
        if (path.Contains(User, StringComparison.Ordinal) || IsOwnPath(path)) return m.Value;
        var q = m.Groups["q"].Value;
        return q + FileMark + ExtensionRegex().Match(path).Value + q;
    }

    private static bool IsOwnPath(string path) =>
        OwnFolderRegex().IsMatch(path) || path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase);

    private static bool KeepAddress(string ip) =>
        ip.StartsWith("127.", StringComparison.Ordinal) || ip is "0.0.0.0" or "::" or "::1" || ip.StartsWith("255.", StringComparison.Ordinal);

    private static string Lookup(string name)
    {
        lock (Gate) return Names.TryGetValue(name, out var t) ? t : name;
    }

    private static Regex? NamesRegex()
    {
        lock (Gate)
        {
            if (_namesRegex != null || Names.Count == 0) return _namesRegex;
            var any = string.Join("|", Names.Keys.OrderByDescending(n => n.Length).Select(Regex.Escape));
            return _namesRegex = new Regex($"(?<![A-Za-z0-9<])(?:{any})(?![A-Za-z0-9>])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
    }

    private static byte[] MachineKey()
    {
        string seed = Environment.MachineName;
        try
        {
            using var crypto = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (crypto?.GetValue("MachineGuid") is string { Length: > 0 } guid) seed = guid;
        }
        catch { /* the PC's name will do */ }
        return SHA256.HashData(Encoding.UTF8.GetBytes("ReadyNetworkWatch.LogTags|" + seed));
    }

    // ------------------------------------------------------------------ patterns

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.None, 2000)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b(?:https?|wss?)://[^\s""'<>|)\]}]+(?:\][^\s""'<>|)}]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex UrlRegex();

    // How .NET names the server in a connection error: "No such host is known. (example.com:443)".
    [GeneratedRegex(@"\((?<host>(?=[^)]*[A-Za-z])[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*):(?<port>\d{1,5})\)", RegexOptions.None, 2000)]
    private static partial Regex HostPortRegex();

    // The speed test's servers are named after the nearest city.
    [GeneratedRegex(@"\b[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.measurement-lab\.org\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex TestServerRegex();

    // C:\Users\name\…, C:\\Users\\name (JSON), C:/Users/name. Public and Default are nobody's.
    [GeneratedRegex(@"(?<pre>\b[A-Za-z]:(?:\\{1,2}|/)(?:Users|Documents and Settings)(?:\\{1,2}|/))(?!(?:Public|Default|Default User|All Users|<user>)(?:[\\/""',;]|$))[^\\/:*?""<>|',;]+(?<rest>(?:(?:\\{1,2}|/)[^\\/:*?""<>|',;]+)*(?:\\|/)*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex HomeFolderRegex();

    [GeneratedRegex(@"^[\\/]+AppData[\\/]+Local[\\/]+(?:Temp[\\/]+)?(?:ReadyNetworkWatch|TrafficAtlas)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex OwnDataRegex();

    // A program named without quotes, as some of Windows' own errors do. Which apps someone has is theirs to tell.
    [GeneratedRegex(@"\b[A-Za-z]:(?:\\{1,2}|/)[^""'<>|:*?\r\n]*?\.(?:exe|dll|sys|com|scr|msi)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ProgramPathRegex();

    [GeneratedRegex(@"\.[A-Za-z0-9]{1,6}(?=$|\s)", RegexOptions.None, 2000)]
    private static partial Regex ExtensionRegex();

    [GeneratedRegex(@"(?<q>['""])(?<path>(?:[A-Za-z]:[\\/]|\\\\)[^'""]*)\k<q>", RegexOptions.None, 2000)]
    private static partial Regex QuotedPathRegex();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]+(?:Windows|Program Files(?: \(x86\))?[\\/]+(?:Ready Network Watch|dotnet|Microsoft))[\\/]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex OwnFolderRegex();

    [GeneratedRegex(@"(?<![\w:-])[0-9A-Fa-f]{2}(?<sep>[:-])(?:[0-9A-Fa-f]{2}\k<sep>){4}[0-9A-Fa-f]{2}(?![\w:-])", RegexOptions.None, 2000)]
    private static partial Regex MacRegex();

    // GUIDs, Windows account IDs, and long hex or base64 strings: tokens, keys, certificate hashes, the IDs of paired PCs.
    [GeneratedRegex(@"\{?(?<![0-9A-Fa-f])[0-9A-Fa-f]{8}-(?:[0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}(?![0-9A-Fa-f])\}?|\bS-1-5-21(?:-\d+){3,}|(?<![0-9A-Fa-f])[0-9A-Fa-f]{32,}(?![0-9A-Fa-f])|(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{43}=", RegexOptions.None, 2000)]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"(?<![\d.])-?\d{1,3}\.\d{2,}\s*,\s*-?\d{1,3}\.\d{2,}(?![\d.])", RegexOptions.None, 2000)]
    private static partial Regex CoordinatesRegex();

    // Not a version number (version 1.2.3.4, Version=10.0.0.0, v1.2.3.4, build 10.0.100.1).
    [GeneratedRegex(@"(?<![A-Za-z0-9.])(?<!\b(?:version|ver|build|v)\s?[:=]?\s?)(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![A-Za-z0-9]|\.\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex IPv4Regex();

    // At least two colons and a letter or "::", so 10:53:00 stays a time.
    [GeneratedRegex(@"(?<![\w:.%])(?=[0-9A-Fa-f:]*[0-9A-Fa-f])(?=[0-9A-Fa-f:]*(?:::|[A-Fa-f]))(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}(?:%[0-9A-Za-z]+)?(?![\w:])", RegexOptions.None, 2000)]
    private static partial Regex IPv6Regex();

    [GeneratedRegex(@"^(?:Network|Unidentified network|Identifying\.*|Ethernet|Wi-?Fi|Local Area Connection)(?:\s*\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex PlainNetworkRegex();
}
