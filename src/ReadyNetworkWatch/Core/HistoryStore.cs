using Microsoft.Data.Sqlite;

namespace ReadyNetworkWatch.Core;

public readonly record struct TrafficRow(long T, string App, string Ip, int Port, int Proto, long Sent, long Recv, int Conns);

public sealed class HostRecord
{
    public string Ip = "";
    public string? Host, Org, Cc, Country, Region, City, Category, Service, Kind;
    public long Asn;
    public double? Lat, Lon;
    public long First, Last;
}

public sealed class AppRecord
{
    public string Key = "";
    public string? Name, Path, Description, Company, Publisher, Signature;
    public long First, Last;
}

/// <summary>
/// SQLite history: per-minute rows (short retention) and per-hour rollups (long retention),
/// plus host/app metadata and alerts. Rows are additive upserts, so partial minutes can be flushed often.
/// </summary>
public sealed class HistoryStore
{
    private readonly string _cs;
    private readonly object _writeGate = new();

    public HistoryStore(string path)
    {
        _cs = new SqliteConnectionStringBuilder { DataSource = path, Cache = SqliteCacheMode.Shared, Pooling = true }.ToString();
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS traffic_min(t INTEGER NOT NULL, app TEXT NOT NULL, ip TEXT NOT NULL, port INTEGER NOT NULL,
                proto INTEGER NOT NULL, sent INTEGER NOT NULL, recv INTEGER NOT NULL, conns INTEGER NOT NULL,
                PRIMARY KEY(t, app, ip, port, proto)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS traffic_hour(t INTEGER NOT NULL, app TEXT NOT NULL, ip TEXT NOT NULL, port INTEGER NOT NULL,
                proto INTEGER NOT NULL, sent INTEGER NOT NULL, recv INTEGER NOT NULL, conns INTEGER NOT NULL,
                PRIMARY KEY(t, app, ip, port, proto)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS hosts(ip TEXT PRIMARY KEY, host TEXT, org TEXT, asn INTEGER, cc TEXT, country TEXT,
                region TEXT, city TEXT, lat REAL, lon REAL, category TEXT, service TEXT, kind TEXT, first INTEGER, last INTEGER);
            CREATE TABLE IF NOT EXISTS apps(key TEXT PRIMARY KEY, name TEXT, path TEXT, description TEXT, company TEXT,
                publisher TEXT, signature TEXT, first INTEGER, last INTEGER);
            CREATE TABLE IF NOT EXISTS alerts(id INTEGER PRIMARY KEY AUTOINCREMENT, t INTEGER, kind TEXT, severity TEXT,
                title TEXT, detail TEXT, app TEXT, ip TEXT);
            CREATE TABLE IF NOT EXISTS countries_seen(cc TEXT PRIMARY KEY, first INTEGER);
            CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v TEXT);
            CREATE INDEX IF NOT EXISTS ix_alerts_t ON alerts(t);
            CREATE TABLE IF NOT EXISTS traffic_net_hour(t INTEGER NOT NULL, net TEXT NOT NULL, sent INTEGER NOT NULL, recv INTEGER NOT NULL,
                PRIMARY KEY(t, net)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS speedtests(id INTEGER PRIMARY KEY AUTOINCREMENT, t INTEGER NOT NULL, kind TEXT NOT NULL,
                adapter TEXT, adapter_kind TEXT, network TEXT, server TEXT, down REAL, up REAL, ping REAL, loaded_ping REAL,
                jitter REAL, loss REAL, link REAL, signal INTEGER, detail TEXT, error TEXT);
            CREATE INDEX IF NOT EXISTS ix_hosts_host ON hosts(host);
            """);
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <param name="netRows">Bytes per network per hour ("wifi|Home-5G"), from <see cref="NetworkInfo"/>.</param>
    public void Write(List<TrafficRow> minuteRows, List<HostRecord> hosts, List<AppRecord> apps, List<(long hour, string net, long sent, long recv)>? netRows = null)
    {
        if (minuteRows.Count == 0 && hosts.Count == 0 && apps.Count == 0 && (netRows == null || netRows.Count == 0)) return;
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            if (minuteRows.Count > 0)
            {
                foreach (var table in new[] { "traffic_min", "traffic_hour" })
                {
                    using var cmd = c.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = $"""
                        INSERT INTO {table}(t, app, ip, port, proto, sent, recv, conns) VALUES($t,$a,$i,$p,$pr,$s,$r,$c)
                        ON CONFLICT(t, app, ip, port, proto) DO UPDATE SET sent = sent + excluded.sent,
                            recv = recv + excluded.recv, conns = conns + excluded.conns;
                        """;
                    var pt = cmd.Parameters.Add("$t", SqliteType.Integer);
                    var pa = cmd.Parameters.Add("$a", SqliteType.Text);
                    var pi = cmd.Parameters.Add("$i", SqliteType.Text);
                    var pp = cmd.Parameters.Add("$p", SqliteType.Integer);
                    var ppr = cmd.Parameters.Add("$pr", SqliteType.Integer);
                    var ps = cmd.Parameters.Add("$s", SqliteType.Integer);
                    var prr = cmd.Parameters.Add("$r", SqliteType.Integer);
                    var pc = cmd.Parameters.Add("$c", SqliteType.Integer);
                    cmd.Prepare();
                    bool hour = table == "traffic_hour";
                    foreach (var r in minuteRows)
                    {
                        pt.Value = hour ? r.T / 60 : r.T;
                        pa.Value = r.App; pi.Value = r.Ip; pp.Value = r.Port; ppr.Value = r.Proto;
                        ps.Value = r.Sent; prr.Value = r.Recv; pc.Value = r.Conns;
                        cmd.ExecuteNonQuery();
                    }
                }
            }
            if (netRows is { Count: > 0 })
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO traffic_net_hour(t, net, sent, recv) VALUES($t,$n,$s,$r)
                    ON CONFLICT(t, net) DO UPDATE SET sent = sent + excluded.sent, recv = recv + excluded.recv;
                    """;
                var pt = cmd.Parameters.Add("$t", SqliteType.Integer);
                var pn = cmd.Parameters.Add("$n", SqliteType.Text);
                var ps = cmd.Parameters.Add("$s", SqliteType.Integer);
                var pr = cmd.Parameters.Add("$r", SqliteType.Integer);
                cmd.Prepare();
                foreach (var (hour, net, sent, recv) in netRows)
                {
                    pt.Value = hour; pn.Value = net; ps.Value = sent; pr.Value = recv;
                    cmd.ExecuteNonQuery();
                }
            }
            foreach (var h in hosts)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO hosts(ip, host, org, asn, cc, country, region, city, lat, lon, category, service, kind, first, last)
                    VALUES($ip,$host,$org,$asn,$cc,$country,$region,$city,$lat,$lon,$cat,$svc,$kind,$first,$last)
                    ON CONFLICT(ip) DO UPDATE SET host=COALESCE(excluded.host, host), org=COALESCE(excluded.org, org),
                        asn=COALESCE(excluded.asn, asn), cc=COALESCE(excluded.cc, cc), country=COALESCE(excluded.country, country),
                        region=COALESCE(excluded.region, region), city=COALESCE(excluded.city, city), lat=COALESCE(excluded.lat, lat),
                        lon=COALESCE(excluded.lon, lon), category=excluded.category, service=COALESCE(excluded.service, service),
                        kind=excluded.kind, last=MAX(last, excluded.last), first=MIN(first, excluded.first);
                    """;
                cmd.Parameters.AddWithValue("$ip", h.Ip);
                cmd.Parameters.AddWithValue("$host", (object?)h.Host ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$org", (object?)h.Org ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$asn", h.Asn == 0 ? DBNull.Value : h.Asn);
                cmd.Parameters.AddWithValue("$cc", (object?)h.Cc ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$country", (object?)h.Country ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$region", (object?)h.Region ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$city", (object?)h.City ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$lat", (object?)h.Lat ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$lon", (object?)h.Lon ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$cat", (object?)h.Category ?? "Other");
                cmd.Parameters.AddWithValue("$svc", (object?)h.Service ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$kind", (object?)h.Kind ?? "public");
                cmd.Parameters.AddWithValue("$first", h.First);
                cmd.Parameters.AddWithValue("$last", h.Last);
                cmd.ExecuteNonQuery();
            }
            foreach (var a in apps)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO apps(key, name, path, description, company, publisher, signature, first, last)
                    VALUES($k,$n,$p,$d,$c,$pub,$sig,$first,$last)
                    ON CONFLICT(key) DO UPDATE SET name=COALESCE(excluded.name, name), path=COALESCE(excluded.path, path),
                        description=COALESCE(excluded.description, description), company=COALESCE(excluded.company, company),
                        publisher=COALESCE(excluded.publisher, publisher),
                        signature=CASE WHEN excluded.signature='unknown' THEN signature ELSE excluded.signature END,
                        last=MAX(last, excluded.last), first=MIN(first, excluded.first);
                    """;
                cmd.Parameters.AddWithValue("$k", a.Key);
                cmd.Parameters.AddWithValue("$n", (object?)a.Name ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$p", (object?)a.Path ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$d", (object?)a.Description ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$c", (object?)a.Company ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$pub", (object?)a.Publisher ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$sig", a.Signature ?? "unknown");
                cmd.Parameters.AddWithValue("$first", a.First);
                cmd.Parameters.AddWithValue("$last", a.Last);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public long AddAlert(AlertItem a)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO alerts(t, kind, severity, title, detail, app, ip) VALUES($t,$k,$s,$ti,$d,$a,$i); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$t", a.Time);
            cmd.Parameters.AddWithValue("$k", a.Kind);
            cmd.Parameters.AddWithValue("$s", a.Severity);
            cmd.Parameters.AddWithValue("$ti", a.Title);
            cmd.Parameters.AddWithValue("$d", a.Detail);
            cmd.Parameters.AddWithValue("$a", (object?)a.App ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$i", (object?)a.Ip ?? DBNull.Value);
            return (long)(cmd.ExecuteScalar() ?? 0L);
        }
    }

    public List<AlertItem> GetAlerts(long from, long to, int limit)
    {
        var list = new List<AlertItem>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, t, kind, severity, title, detail, app, ip FROM alerts WHERE t BETWEEN $f AND $to ORDER BY t DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$f", from);
        cmd.Parameters.AddWithValue("$to", to);
        cmd.Parameters.AddWithValue("$l", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new AlertItem
            {
                Id = r.GetInt64(0), Time = r.GetInt64(1), Kind = r.GetString(2), Severity = r.GetString(3),
                Title = r.GetString(4), Detail = r.GetString(5), App = r.IsDBNull(6) ? null : r.GetString(6),
                Ip = r.IsDBNull(7) ? null : r.GetString(7),
            });
        return list;
    }

    public HashSet<string> KnownApps() => StringSet("SELECT key FROM apps");
    public HashSet<string> KnownCountries() => StringSet("SELECT cc FROM countries_seen");

    public void MarkCountry(string cc, long t)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO countries_seen(cc, first) VALUES($c, $t)";
            cmd.Parameters.AddWithValue("$c", cc);
            cmd.Parameters.AddWithValue("$t", t);
            cmd.ExecuteNonQuery();
        }
    }

    private HashSet<string> StringSet(string sql)
    {
        var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read()) if (!r.IsDBNull(0)) s.Add(r.GetString(0));
        return s;
    }

    public string? GetMeta(string k)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT v FROM meta WHERE k=$k";
        cmd.Parameters.AddWithValue("$k", k);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string k, string v)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO meta(k, v) VALUES($k,$v) ON CONFLICT(k) DO UPDATE SET v=excluded.v";
            cmd.Parameters.AddWithValue("$k", k);
            cmd.Parameters.AddWithValue("$v", v);
            cmd.ExecuteNonQuery();
        }
    }

    public void Prune(int minuteDays, int hourDays)
    {
        lock (_writeGate)
        {
            using var c = Open();
            long nowMin = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM traffic_min WHERE t < $t";
                cmd.Parameters.AddWithValue("$t", nowMin - Math.Max(1, minuteDays) * 1440L);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM traffic_hour WHERE t < $t";
                cmd.Parameters.AddWithValue("$t", nowMin / 60 - Math.Max(7, hourDays) * 24L);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM alerts WHERE t < $t";
                cmd.Parameters.AddWithValue("$t", (nowMin - Math.Max(7, hourDays) * 1440L) * 60_000);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM traffic_net_hour WHERE t < $t; DELETE FROM speedtests WHERE t < $ms;";
                cmd.Parameters.AddWithValue("$t", nowMin / 60 - Math.Max(7, hourDays) * 24L);
                cmd.Parameters.AddWithValue("$ms", (nowMin - Math.Max(7, hourDays) * 1440L) * 60_000);
                cmd.ExecuteNonQuery();
            }
        }
    }

    public void ClearAll()
    {
        lock (_writeGate)
        {
            using var c = Open();
            Exec(c, "DELETE FROM traffic_min; DELETE FROM traffic_hour; DELETE FROM hosts; DELETE FROM apps; DELETE FROM alerts; DELETE FROM countries_seen; DELETE FROM traffic_net_hour; DELETE FROM speedtests;");
            Exec(c, "VACUUM;");
        }
    }

    // ------------------------------------------------------------------ speed tests

    public long AddSpeedTest(SpeedTestResult r)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO speedtests(t, kind, adapter, adapter_kind, network, server, down, up, ping, loaded_ping, jitter, loss, link, signal, detail, error)
                VALUES($t,$k,$a,$ak,$n,$s,$d,$u,$p,$lp,$j,$l,$link,$sig,$det,$e); SELECT last_insert_rowid();
                """;
            object N(object? v) => v ?? DBNull.Value;
            cmd.Parameters.AddWithValue("$t", r.T);
            cmd.Parameters.AddWithValue("$k", r.Kind);
            cmd.Parameters.AddWithValue("$a", N(r.Adapter));
            cmd.Parameters.AddWithValue("$ak", N(r.AdapterKind));
            cmd.Parameters.AddWithValue("$n", N(r.Network));
            cmd.Parameters.AddWithValue("$s", N(r.Server));
            cmd.Parameters.AddWithValue("$d", r.DownBps);
            cmd.Parameters.AddWithValue("$u", r.UpBps);
            cmd.Parameters.AddWithValue("$p", N(r.PingMs));
            cmd.Parameters.AddWithValue("$lp", N(r.LoadedPingMs));
            cmd.Parameters.AddWithValue("$j", N(r.JitterMs));
            cmd.Parameters.AddWithValue("$l", N(r.LossPct));
            cmd.Parameters.AddWithValue("$link", r.LinkBps);
            cmd.Parameters.AddWithValue("$sig", N(r.Signal));
            cmd.Parameters.AddWithValue("$det", N(r.Detail));
            cmd.Parameters.AddWithValue("$e", N(r.Error));
            return (long)(cmd.ExecuteScalar() ?? 0L);
        }
    }

    public List<SpeedTestResult> GetSpeedTests(int limit)
    {
        var list = new List<SpeedTestResult>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, t, kind, adapter, adapter_kind, network, server, down, up, ping, loaded_ping, jitter, loss, link, signal, detail, error FROM speedtests ORDER BY t DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$l", limit);
        using var r = cmd.ExecuteReader();
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        double? D(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
        while (r.Read())
            list.Add(new SpeedTestResult
            {
                Id = r.GetInt64(0), T = r.GetInt64(1), Kind = r.GetString(2), Adapter = S(3), AdapterKind = S(4), Network = S(5), Server = S(6),
                DownBps = D(7) ?? 0, UpBps = D(8) ?? 0, PingMs = D(9), LoadedPingMs = D(10), JitterMs = D(11), LossPct = D(12), LinkBps = D(13) ?? 0,
                Signal = r.IsDBNull(14) ? null : r.GetInt32(14), Detail = S(15), Error = S(16),
            });
        return list;
    }

    // ------------------------------------------------------------------ monthly usage, networks, search

    /// <summary>Internet traffic (to public addresses) per hour from <paramref name="fromHour"/> on: (hour, sent, received).</summary>
    public List<(long hour, long sent, long recv)> InternetByHour(long fromHour)
    {
        var list = new List<(long, long, long)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT t, SUM(sent), SUM(recv) FROM traffic_hour WHERE t >= $a
              AND ip NOT IN (SELECT ip FROM hosts WHERE kind IS NOT NULL AND kind <> 'public') GROUP BY t ORDER BY t
            """;
        cmd.Parameters.AddWithValue("$a", fromHour);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>Bytes per network ("wifi|Home-5G") between two hours.</summary>
    public List<(string net, long sent, long recv)> NetworkTotals(long fromHour, long toHour)
    {
        var list = new List<(string, long, long)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT net, SUM(sent), SUM(recv) FROM traffic_net_hour WHERE t BETWEEN $a AND $b GROUP BY net ORDER BY SUM(sent + recv) DESC";
        cmd.Parameters.AddWithValue("$a", fromHour);
        cmd.Parameters.AddWithValue("$b", toHour);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    /// <summary>Bytes per network per day (local days), for the per-network chart.</summary>
    public List<(long hour, string net, long bytes)> NetworkByHour(long fromHour, long toHour)
    {
        var list = new List<(long, string, long)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT t, net, sent + recv FROM traffic_net_hour WHERE t BETWEEN $a AND $b";
        cmd.Parameters.AddWithValue("$a", fromHour);
        cmd.Parameters.AddWithValue("$b", toHour);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2)));
        return list;
    }

    public long SizeBytes(string path)
    {
        try { return new FileInfo(path).Length + (File.Exists(path + "-wal") ? new FileInfo(path + "-wal").Length : 0); }
        catch { return 0; }
    }
}
