using System.Text;
using Microsoft.Data.Sqlite;
using ReadyNetworkWatch.Enrichment;

namespace ReadyNetworkWatch.Core;

/// <summary>Aggregates history (minute or hour rows) into everything the Reports, Apps and history map views need.</summary>
public sealed class ReportBuilder
{
    private readonly HistoryStore _store;
    private readonly AppSettings _settings;
    private readonly Func<ExclusionSet> _exclusions;

    /// <param name="exclusions">The current exclusion list: excluded apps and servers are left out of every report,
    /// including history recorded before they were excluded.</param>
    public ReportBuilder(HistoryStore store, AppSettings settings, Func<ExclusionSet> exclusions)
    {
        _store = store;
        _settings = settings;
        _exclusions = exclusions;
    }

    private string Excluded(SqliteCommand cmd) => _exclusions().Sql(cmd);

    private sealed class Agg
    {
        public long S, R, C;
        public HashSet<string>? Hosts;
        public void Add(long s, long r, long c) { S += s; R += r; C += c; }
    }

    private readonly record struct Row(string App, string Ip, int Port, int Proto, long S, long R, long C);

    private (string table, long a, long b, long unitMs) Pick(long fromMs, long toMs)
    {
        long range = toMs - fromMs;
        long minuteFloor = NetUtil.NowMs() - (long)_settings.MinuteRetentionDays * 86_400_000;
        bool minute = range <= 2 * 86_400_000L && fromMs >= minuteFloor;
        return minute
            ? ("traffic_min", fromMs / 60_000, toMs / 60_000, 60_000)
            : ("traffic_hour", fromMs / 3_600_000, toMs / 3_600_000, 3_600_000);
    }

    private List<Row> Rows(SqliteConnection c, string table, long a, long b, string? appFilter)
    {
        var list = new List<Row>();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT app, ip, port, proto, SUM(sent), SUM(recv), SUM(conns) FROM {table} WHERE t BETWEEN $a AND $b"
            + (appFilter != null ? " AND app = $app" : "") + Excluded(cmd) + " GROUP BY app, ip, port, proto";
        cmd.Parameters.AddWithValue("$a", a);
        cmd.Parameters.AddWithValue("$b", b);
        if (appFilter != null) cmd.Parameters.AddWithValue("$app", appFilter);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new Row(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6)));
        return list;
    }

    private static Dictionary<string, HostRecord> LoadHosts(SqliteConnection c)
    {
        var d = new Dictionary<string, HostRecord>();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ip, host, org, asn, cc, country, region, city, lat, lon, category, service, kind, first, last FROM hosts";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            d[r.GetString(0)] = new HostRecord
            {
                Ip = r.GetString(0), Host = S(r, 1), Org = S(r, 2), Asn = r.IsDBNull(3) ? 0 : r.GetInt64(3), Cc = S(r, 4),
                Country = S(r, 5), Region = S(r, 6), City = S(r, 7), Lat = r.IsDBNull(8) ? null : r.GetDouble(8),
                Lon = r.IsDBNull(9) ? null : r.GetDouble(9), Category = S(r, 10), Service = S(r, 11), Kind = S(r, 12),
                First = r.IsDBNull(13) ? 0 : r.GetInt64(13), Last = r.IsDBNull(14) ? 0 : r.GetInt64(14),
            };
        }
        return d;
    }

    private static Dictionary<string, AppRecord> LoadApps(SqliteConnection c)
    {
        var d = new Dictionary<string, AppRecord>(StringComparer.OrdinalIgnoreCase);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT key, name, path, description, company, publisher, signature, first, last FROM apps";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            d[r.GetString(0)] = new AppRecord
            {
                Key = r.GetString(0), Name = S(r, 1), Path = S(r, 2), Description = S(r, 3), Company = S(r, 4),
                Publisher = S(r, 5), Signature = S(r, 6), First = r.IsDBNull(7) ? 0 : r.GetInt64(7), Last = r.IsDBNull(8) ? 0 : r.GetInt64(8),
            };
        return d;
    }

    private static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static long BucketMs(long range)
    {
        long[] steps = { 60_000, 300_000, 900_000, 1_800_000, 3_600_000, 10_800_000, 21_600_000, 43_200_000, 86_400_000 };
        foreach (var s in steps) if (range / s <= 180) return s;
        return 86_400_000;
    }

    private List<double[]> Timeline(SqliteConnection c, string table, long a, long b, long unitMs, long fromMs, long toMs, string? app)
    {
        long bucket = Math.Max(unitMs, BucketMs(toMs - fromMs));
        long per = bucket / unitMs;
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT (t / $p) * $p AS bk, SUM(sent), SUM(recv) FROM {table} WHERE t BETWEEN $a AND $b"
            + (app != null ? " AND app = $app" : "") + Excluded(cmd) + " GROUP BY bk ORDER BY bk";
        cmd.Parameters.AddWithValue("$p", per);
        cmd.Parameters.AddWithValue("$a", a);
        cmd.Parameters.AddWithValue("$b", b);
        if (app != null) cmd.Parameters.AddWithValue("$app", app);
        var map = new Dictionary<long, (long s, long r)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) map[r.GetInt64(0) * unitMs] = (r.GetInt64(1), r.GetInt64(2));
        var list = new List<double[]>();
        for (long t = fromMs / bucket * bucket; t <= toMs; t += bucket)
        {
            map.TryGetValue(t, out var v);
            list.Add(new double[] { t, v.s, v.r });
        }
        return list;
    }

    private List<double[]> Heatmap(SqliteConnection c, long fromMs, long toMs, string? app)
    {
        var grid = new double[7, 24];
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT t, SUM(sent + recv) FROM traffic_hour WHERE t BETWEEN $a AND $b" + (app != null ? " AND app = $app" : "") + Excluded(cmd) + " GROUP BY t";
        cmd.Parameters.AddWithValue("$a", fromMs / 3_600_000);
        cmd.Parameters.AddWithValue("$b", toMs / 3_600_000);
        if (app != null) cmd.Parameters.AddWithValue("$app", app);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var local = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0) * 3_600_000).ToLocalTime();
            grid[(int)local.DayOfWeek, local.Hour] += r.GetInt64(1);
        }
        var list = new List<double[]>();
        for (int d = 0; d < 7; d++) for (int h = 0; h < 24; h++) list.Add(new double[] { d, h, grid[d, h] });
        return list;
    }

    public object Build(long fromMs, long toMs, string? appFilter = null)
    {
        var (table, a, b, unit) = Pick(fromMs, toMs);
        using var c = _store.Open();
        var rows = Rows(c, table, a, b, appFilter);
        var hosts = LoadHosts(c);
        var apps = LoadApps(c);

        var byApp = new Dictionary<string, Agg>(StringComparer.OrdinalIgnoreCase);
        var byCountry = new Dictionary<string, Agg>();
        var byOrg = new Dictionary<string, Agg>();
        var byDomain = new Dictionary<string, Agg>();
        var byCat = new Dictionary<string, Agg>();
        var byService = new Dictionary<(int proto, int port), Agg>();
        var byProto = new Dictionary<int, Agg>();
        var byHost = new Dictionary<string, Agg>();
        var hostApps = new Dictionary<string, HashSet<string>>();
        var appCountry = new Dictionary<(string app, string cc), long>();
        long totS = 0, totR = 0, totC = 0;

        static Agg Get<TK>(Dictionary<TK, Agg> d, TK k) where TK : notnull
        {
            if (!d.TryGetValue(k, out var x)) d[k] = x = new Agg { Hosts = new() };
            return x;
        }

        foreach (var row in rows)
        {
            hosts.TryGetValue(row.Ip, out var h);
            totS += row.S; totR += row.R; totC += row.C;
            var ag = Get(byApp, row.App); ag.Add(row.S, row.R, row.C); ag.Hosts!.Add(row.Ip);
            var cc = h?.Cc ?? (h?.Kind is "lan" or "multicast" ? "LAN" : "??");
            var cg = Get(byCountry, cc); cg.Add(row.S, row.R, row.C); cg.Hosts!.Add(row.Ip);
            if (h?.Org != null) { var og = Get(byOrg, h.Org + "|" + h.Asn); og.Add(row.S, row.R, row.C); og.Hosts!.Add(row.Ip); }
            var dom = Classifier.RegisteredDomain(h?.Host);
            if (dom != null && h?.Kind == "public") { var dg = Get(byDomain, dom); dg.Add(row.S, row.R, row.C); dg.Hosts!.Add(row.Ip); }
            var cat = h?.Category ?? "Other";
            var kg = Get(byCat, cat); kg.Add(row.S, row.R, row.C); kg.Hosts!.Add(row.Ip);
            Get(byService, (row.Proto, row.Port)).Add(row.S, row.R, row.C);
            Get(byProto, row.Proto).Add(row.S, row.R, row.C);
            Get(byHost, row.Ip).Add(row.S, row.R, row.C);
            if (!hostApps.TryGetValue(row.Ip, out var ha)) hostApps[row.Ip] = ha = new(StringComparer.OrdinalIgnoreCase);
            ha.Add(row.App);
            var key = (row.App, cc);
            appCountry[key] = appCountry.GetValueOrDefault(key) + row.S + row.R;
        }

        string AppLabel(string k) => apps.TryGetValue(k, out var ar) ? ar.Description ?? ar.Name ?? k : k;
        string CountryName(string cc)
        {
            if (cc == "LAN") return "Local network";
            if (cc == "??") return "Unknown location";
            var h = hosts.Values.FirstOrDefault(x => x.Cc == cc && x.Country != null);
            return h?.Country ?? cc;
        }

        var countryNames = byCountry.Keys.ToDictionary(k => k, CountryName);

        return new
        {
            range = new { from = fromMs, to = toMs, table, bucket = Math.Max(unit, BucketMs(toMs - fromMs)) },
            totals = new
            {
                sent = totS, recv = totR, conns = totC, hosts = byHost.Count, apps = byApp.Count,
                countries = byCountry.Keys.Count(k => k.Length == 2),
            },
            timeline = Timeline(c, table, a, b, unit, fromMs, toMs, appFilter),
            heatmap = Heatmap(c, fromMs, toMs, appFilter),
            apps = byApp.OrderByDescending(x => x.Value.S + x.Value.R).Take(40).Select(x =>
            {
                apps.TryGetValue(x.Key, out var ar);
                return new
                {
                    key = x.Key, label = AppLabel(x.Key), name = ar?.Name, path = ar?.Path, company = ar?.Company,
                    pub = ar?.Publisher, sig = ar?.Signature, first = ar?.First, s = x.Value.S, r = x.Value.R, c = x.Value.C,
                    hosts = x.Value.Hosts!.Count,
                };
            }).ToList(),
            countries = byCountry.OrderByDescending(x => x.Value.S + x.Value.R).Select(x => new
            {
                cc = x.Key, name = countryNames[x.Key], s = x.Value.S, r = x.Value.R, c = x.Value.C, hosts = x.Value.Hosts!.Count,
            }).ToList(),
            orgs = byOrg.OrderByDescending(x => x.Value.S + x.Value.R).Take(30).Select(x =>
            {
                var parts = x.Key.Split('|');
                return new { org = Classifier.PrettyOrg(parts[0]), raw = parts[0], asn = parts.Length > 1 ? parts[1] : "", s = x.Value.S, r = x.Value.R, c = x.Value.C, hosts = x.Value.Hosts!.Count };
            }).ToList(),
            domains = byDomain.OrderByDescending(x => x.Value.S + x.Value.R).Take(30).Select(x => new
            {
                domain = x.Key, s = x.Value.S, r = x.Value.R, c = x.Value.C, hosts = x.Value.Hosts!.Count,
                cat = Classifier.Categorize(x.Key, null, AddrKind.Public).category,
            }).ToList(),
            categories = byCat.OrderByDescending(x => x.Value.S + x.Value.R).Select(x => new
            {
                cat = x.Key, s = x.Value.S, r = x.Value.R, c = x.Value.C, hosts = x.Value.Hosts!.Count,
            }).ToList(),
            services = byService.OrderByDescending(x => x.Value.S + x.Value.R).Take(20).Select(x => new
            {
                proto = x.Key.proto == 17 ? "UDP" : "TCP", port = x.Key.port,
                name = Classifier.ServiceName(x.Key.proto == 17 ? Proto.Udp : Proto.Tcp, x.Key.port),
                s = x.Value.S, r = x.Value.R, c = x.Value.C,
            }).ToList(),
            protocols = byProto.Select(x => new { proto = x.Key == 17 ? "UDP" : "TCP", s = x.Value.S, r = x.Value.R, c = x.Value.C }).ToList(),
            flows = appCountry.OrderByDescending(x => x.Value).Take(60).Select(x => new
            {
                app = x.Key.app, appLabel = AppLabel(x.Key.app), cc = x.Key.cc, country = countryNames.GetValueOrDefault(x.Key.cc, x.Key.cc), v = x.Value,
            }).ToList(),
            hosts = byHost.OrderByDescending(x => x.Value.S + x.Value.R).Take(3000).Select(x =>
            {
                hosts.TryGetValue(x.Key, out var h);
                return new
                {
                    ip = x.Key, host = h?.Host, org = h?.Org, asn = h?.Asn, cc = h?.Cc, country = h?.Country, city = h?.City,
                    region = h?.Region, lat = h?.Lat, lon = h?.Lon, cat = h?.Category, svc = h?.Service, kind = h?.Kind ?? "public",
                    s = x.Value.S, r = x.Value.R, c = x.Value.C, apps = hostApps[x.Key].ToArray(), f = h?.First, l = h?.Last,
                };
            }).ToList(),
            newApps = apps.Values.Where(x => x.First >= fromMs && x.First <= toMs).OrderByDescending(x => x.First)
                .Select(x => new { key = x.Key, label = x.Description ?? x.Name ?? x.Key, first = x.First }).Take(30).ToList(),
            newHosts = hosts.Values.Where(x => x.First >= fromMs && x.First <= toMs && x.Kind == "public").OrderByDescending(x => x.First)
                .Select(x => new { ip = x.Ip, host = x.Host, org = x.Org, country = x.Country, first = x.First }).Take(30).ToList(),
            alerts = _store.GetAlerts(fromMs, toMs, 200),
            networks = appFilter != null ? null : _store.NetworkTotals(fromMs / 3_600_000, toMs / 3_600_000)
                .Where(x => !x.net.StartsWith("loopback|", StringComparison.Ordinal))
                .Select(x => NetworkRow(x.net, x.sent, x.recv)).ToList(),
        };
    }

    /// <summary>A per-network total for the UI: "wifi|Home-5G" becomes kind wifi, name Home-5G.</summary>
    public static object NetworkRow(string net, long sent, long recv)
    {
        int bar = net.IndexOf('|');
        string kind = bar > 0 ? net[..bar] : "other", name = bar > 0 ? net[(bar + 1)..] : net;
        return new { key = net, kind, kindLabel = NetworkInfo.KindLabel(kind), name, s = sent, r = recv };
    }

    // ------------------------------------------------------------------ history search

    /// <summary>
    /// Finds servers (by address, host name, company, country or city), companies, countries and apps matching
    /// <paramref name="q"/> in the history between two times, with what each exchanged in that time.
    /// </summary>
    public object Search(string q, long fromMs, long toMs, Func<System.Net.IPAddress, string?, string?>? threat)
    {
        q = q.Trim();
        if (q.Length > 200) q = q[..200];
        long a = fromMs / 3_600_000, b = toMs / 3_600_000;
        using var c = _store.Open();
        string like = "%" + q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

        // Traffic per server and app in the range, with excluded history left out.
        string Tr(SqliteCommand cmd) =>
            "WITH tr AS (SELECT ip, app, SUM(sent) s, SUM(recv) r, SUM(conns) c, MIN(t) f, MAX(t) l FROM traffic_hour WHERE t BETWEEN $a AND $b"
            + Excluded(cmd) + " GROUP BY ip, app) ";
        SqliteCommand Cmd(Func<SqliteCommand, string> sql)
        {
            var cmd = c.CreateCommand();
            cmd.CommandText = sql(cmd);
            cmd.Parameters.AddWithValue("$a", a);
            cmd.Parameters.AddWithValue("$b", b);
            cmd.Parameters.AddWithValue("$q", like);
            cmd.Parameters.AddWithValue("$cc", q.ToUpperInvariant());
            return cmd;
        }

        var servers = new List<object>();
        using (var cmd = Cmd(x => Tr(x) + """
            SELECT h.ip, h.host, h.org, h.cc, h.country, h.city, h.category, h.service, h.kind,
                   SUM(tr.s), SUM(tr.r), SUM(tr.c), group_concat(tr.app, char(31)), MIN(tr.f), MAX(tr.l)
            FROM tr JOIN hosts h ON h.ip = tr.ip
            WHERE h.ip LIKE $q ESCAPE '\' OR h.host LIKE $q ESCAPE '\' OR h.org LIKE $q ESCAPE '\' OR h.country LIKE $q ESCAPE '\'
               OR h.city LIKE $q ESCAPE '\' OR h.service LIKE $q ESCAPE '\' OR upper(h.cc) = $cc
            GROUP BY h.ip ORDER BY SUM(tr.s + tr.r) DESC LIMIT 300
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                string ip = r.GetString(0);
                string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                string? thr = null;
                if (threat != null && System.Net.IPAddress.TryParse(ip, out var addr)) thr = threat(addr, S(1));
                servers.Add(new
                {
                    ip, host = S(1), org = S(2) is { } o ? Classifier.PrettyOrg(o) : null, rawOrg = S(2), cc = S(3), country = S(4), city = S(5),
                    cat = S(6), svc = S(7), kind = S(8) ?? "public", s = r.GetInt64(9), r = r.GetInt64(10), c = r.GetInt64(11),
                    apps = (S(12) ?? "").Split('\u001f', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    f = r.GetInt64(13) * 3_600_000, l = r.GetInt64(14) * 3_600_000 + 3_599_999, thr,
                });
            }

        var orgs = new List<object>();
        using (var cmd = Cmd(x => Tr(x) + """
            SELECT h.org, SUM(tr.s), SUM(tr.r), COUNT(DISTINCT h.ip), group_concat(DISTINCT h.cc)
            FROM tr JOIN hosts h ON h.ip = tr.ip
            WHERE h.org LIKE $q ESCAPE '\' GROUP BY h.org ORDER BY SUM(tr.s + tr.r) DESC LIMIT 30
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                orgs.Add(new
                {
                    org = Classifier.PrettyOrg(r.GetString(0)), raw = r.GetString(0), s = r.GetInt64(1), r = r.GetInt64(2), hosts = r.GetInt64(3),
                    ccs = r.IsDBNull(4) ? Array.Empty<string>() : r.GetString(4).Split(',', StringSplitOptions.RemoveEmptyEntries),
                });

        var countries = new List<object>();
        using (var cmd = Cmd(x => Tr(x) + """
            SELECT h.cc, MAX(h.country), SUM(tr.s), SUM(tr.r), COUNT(DISTINCT h.ip)
            FROM tr JOIN hosts h ON h.ip = tr.ip
            WHERE h.cc IS NOT NULL AND (h.country LIKE $q ESCAPE '\' OR upper(h.cc) = $cc)
            GROUP BY h.cc ORDER BY SUM(tr.s + tr.r) DESC LIMIT 20
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                countries.Add(new { cc = r.GetString(0), name = r.IsDBNull(1) ? r.GetString(0) : r.GetString(1), s = r.GetInt64(2), r = r.GetInt64(3), hosts = r.GetInt64(4) });

        var apps = new List<object>();
        using (var cmd = Cmd(x => Tr(x) + """
            SELECT tr.app, a.name, a.description, a.company, a.path, a.signature, SUM(tr.s), SUM(tr.r), COUNT(DISTINCT tr.ip), MIN(tr.f), MAX(tr.l)
            FROM tr LEFT JOIN apps a ON a.key = tr.app
            WHERE tr.app LIKE $q ESCAPE '\' OR a.name LIKE $q ESCAPE '\' OR a.description LIKE $q ESCAPE '\'
               OR a.company LIKE $q ESCAPE '\' OR a.path LIKE $q ESCAPE '\' OR a.publisher LIKE $q ESCAPE '\'
            GROUP BY tr.app ORDER BY SUM(tr.s + tr.r) DESC LIMIT 50
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                apps.Add(new
                {
                    key = r.GetString(0), label = S(2) ?? S(1) ?? r.GetString(0), company = S(3), path = S(4), sig = S(5),
                    s = r.GetInt64(6), r = r.GetInt64(7), hosts = r.GetInt64(8),
                    f = r.GetInt64(9) * 3_600_000, l = r.GetInt64(10) * 3_600_000 + 3_599_999,
                });
            }
        return new { q, from = fromMs, to = toMs, servers, orgs, countries, apps };
    }

    /// <summary>CSV export of history rows for the range, joined with host metadata.</summary>
    public string Csv(long fromMs, long toMs)
    {
        var (table, a, b, unit) = Pick(fromMs, toMs);
        using var c = _store.Open();
        var hosts = LoadHosts(c);
        var apps = LoadApps(c);
        var sb = new StringBuilder();
        sb.AppendLine("time,app,app_description,remote_ip,host,organization,asn,country,city,protocol,port,service,category,bytes_sent,bytes_received,connections");
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT t, app, ip, port, proto, sent, recv, conns FROM {table} WHERE t BETWEEN $a AND $b" + Excluded(cmd) + " ORDER BY t";
        cmd.Parameters.AddWithValue("$a", a);
        cmd.Parameters.AddWithValue("$b", b);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var t = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0) * unit).ToLocalTime();
            var app = r.GetString(1); var ip = r.GetString(2); int port = r.GetInt32(3); int proto = r.GetInt32(4);
            hosts.TryGetValue(ip, out var h);
            apps.TryGetValue(app, out var ar);
            var pr = proto == 17 ? Proto.Udp : Proto.Tcp;
            sb.AppendJoin(',', new[]
            {
                t.ToString("yyyy-MM-dd HH:mm"), Q(app), Q(ar?.Description), ip, Q(h?.Host), Q(h?.Org), h?.Asn.ToString() ?? "",
                Q(h?.Country), Q(h?.City), pr.ToString().ToUpperInvariant(), port.ToString(), Q(Classifier.ServiceName(pr, port)),
                Q(h?.Category), r.GetInt64(5).ToString(), r.GetInt64(6).ToString(), r.GetInt64(7).ToString(),
            });
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string Q(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 && !"=+-@".Contains(s[0])) return s;
        var safe = "=+-@".Contains(s[0]) ? "'" + s : s;   // keep spreadsheet apps from treating values as formulas
        return "\"" + safe.Replace("\"", "\"\"") + "\"";
    }
}
