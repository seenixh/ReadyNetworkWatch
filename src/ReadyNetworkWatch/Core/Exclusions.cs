using System.Net;
using Microsoft.Data.Sqlite;

namespace ReadyNetworkWatch.Core;

/// <summary>
/// One entry on the exclusion list: a server address, a host name (and its subdomains), an app, a company (the network
/// owner, as the location database names it) or a country. The watch list uses the same entries (company or country).
/// </summary>
public sealed class ExclusionRule
{
    public static readonly HashSet<string> Kinds = new() { "ip", "host", "app", "org", "country" };

    public string Kind { get; set; } = "";    // ip | host | app | org | country
    public string Value { get; set; } = "";
    public string? Label { get; set; }        // what the user saw when excluding it (host name, app description)
    public long Added { get; set; }

    /// <summary>Checks and tidies a new rule: IPs in standard form, host names in lower case without "*." or a trailing dot.</summary>
    public static (ExclusionRule? rule, string? error) Create(string? kind, string? value, string? label)
    {
        value = (value ?? "").Trim();
        if (value.Length == 0) return (null, "Enter what to exclude.");
        switch (kind)
        {
            case "ip":
                if (!IPAddress.TryParse(value, out var ip)) return (null, $"\"{value}\" isn't an IP address.");
                value = NetUtil.Normalize(ip).ToString();
                break;
            case "host":
                value = value.ToLowerInvariant().TrimEnd('.');
                if (value.StartsWith("*.")) value = value[2..];
                if (value.Length == 0 || value.Length > 253 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
                    return (null, $"\"{value}\" isn't a host name (like example.com).");
                break;
            case "app":
                if (value.Length > 260) return (null, "That app name is too long.");
                break;
            case "org":
                if (value.Length > 200) return (null, "That company name is too long.");
                break;
            case "country":
                value = value.ToUpperInvariant();
                if (value.Length != 2 || !value.All(char.IsAsciiLetterUpper)) return (null, $"\"{value}\" isn't a two-letter country code (like DE or US).");
                break;
            default:
                return (null, "Choose an address, a host name, an app, a company or a country.");
        }
        return (new ExclusionRule { Kind = kind, Value = value, Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(), Added = NetUtil.NowMs() }, null);
    }

    public bool SameAs(string kind, string value) =>
        Kind == kind && string.Equals(Value, value, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The exclusion list, ready for matching. Excluded traffic is dropped as it is captured (not counted, mapped,
/// recorded or alerted on), and history recorded before it was excluded is left out of reports.
/// </summary>
public sealed class ExclusionSet
{
    public static readonly ExclusionSet Empty = new(Array.Empty<ExclusionRule>());

    private readonly HashSet<IPAddress> _ips = new();
    private readonly HashSet<string> _ipText = new();
    private readonly List<string> _hosts = new();
    private readonly HashSet<string> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _orgs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ccs = new(StringComparer.OrdinalIgnoreCase);

    public ExclusionSet(IEnumerable<ExclusionRule> rules)
    {
        foreach (var r in rules)
        {
            switch (r.Kind)
            {
                case "ip" when IPAddress.TryParse(r.Value, out var ip):
                    ip = NetUtil.Normalize(ip);
                    _ips.Add(ip); _ipText.Add(ip.ToString());
                    break;
                case "host" when r.Value.Length > 0: _hosts.Add(r.Value.ToLowerInvariant()); break;
                case "app" when r.Value.Length > 0: _apps.Add(r.Value); break;
                case "org" when r.Value.Length > 0: _orgs.Add(r.Value); break;
                case "country" when r.Value.Length == 2: _ccs.Add(r.Value.ToUpperInvariant()); break;
            }
        }
    }

    public bool Any => _ips.Count + _hosts.Count + _apps.Count + _orgs.Count + _ccs.Count > 0;
    public bool HasHosts => _hosts.Count > 0;
    /// <summary>Has company or country entries (which need the location database to match).</summary>
    public bool HasGeo => _orgs.Count + _ccs.Count > 0;

    public bool Org(string? org) => !string.IsNullOrEmpty(org) && _orgs.Contains(org);
    public bool Country(string? cc) => !string.IsNullOrEmpty(cc) && _ccs.Contains(cc);

    /// <summary>The company or country entry a server falls under ("org" / "country" and the value), or null.</summary>
    public (string kind, string value)? GeoMatch(string? cc, string? org) =>
        Country(cc) ? ("country", cc!.ToUpperInvariant()) : Org(org) ? ("org", org!) : null;

    public bool App(string? appKey) => appKey != null && _apps.Contains(appKey);
    public bool Ip(IPAddress ip) => _ips.Contains(ip);
    public bool Ip(string ip) => _ipText.Contains(ip);

    /// <summary>A host rule covers that name and everything under it: "example.com" also excludes "cdn.example.com".</summary>
    public bool Host(string? name)
    {
        if (string.IsNullOrEmpty(name) || _hosts.Count == 0) return false;
        name = name.TrimEnd('.').ToLowerInvariant();
        foreach (var h in _hosts)
            if (name == h || name.EndsWith("." + h, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// " AND …" conditions that leave excluded rows out of a query on traffic_min / traffic_hour (columns app, ip),
    /// with the parameters added to <paramref name="cmd"/>. Host rules use the names recorded in the hosts table.
    /// </summary>
    public string Sql(SqliteCommand cmd)
    {
        if (!Any) return "";
        var parts = new List<string>();
        int n = 0;
        string P(object v) { var name = "$x" + n++; cmd.Parameters.AddWithValue(name, v); return name; }
        if (_apps.Count > 0) parts.Add($"app NOT IN ({string.Join(", ", _apps.Select(a => P(a)))})");
        if (_ipText.Count > 0) parts.Add($"ip NOT IN ({string.Join(", ", _ipText.Select(i => P(i)))})");
        if (_hosts.Count > 0)
            parts.Add("ip NOT IN (SELECT ip FROM hosts WHERE " + string.Join(" OR ", _hosts.Select(h =>
                $"lower(host) = {P(h)} OR lower(host) LIKE {P("%." + h.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_"))} ESCAPE '\\'")) + ")");
        if (HasGeo)
        {
            // SQLite's lower() only folds ASCII letters, so the values are folded the same way.
            var geo = new List<string>();
            if (_ccs.Count > 0) geo.Add($"upper(cc) IN ({string.Join(", ", _ccs.Select(c => P(c.ToUpperInvariant())))})");
            if (_orgs.Count > 0) geo.Add($"lower(org) IN ({string.Join(", ", _orgs.Select(o => P(AsciiLower(o))))})");
            parts.Add("ip NOT IN (SELECT ip FROM hosts WHERE " + string.Join(" OR ", geo) + ")");
        }
        return " AND " + string.Join(" AND ", parts);
    }

    private static string AsciiLower(string s) => string.Concat(s.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c));
}
