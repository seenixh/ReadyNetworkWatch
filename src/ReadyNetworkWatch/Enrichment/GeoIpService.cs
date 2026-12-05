using System.IO.Compression;
using System.Net;
using MaxMind.Db;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Enrichment;

/// <summary>
/// Offline IP geolocation using the free DB-IP "Lite" databases (CC BY 4.0, https://db-ip.com).
/// Lookups never leave the machine; the databases are downloaded once on request.
/// </summary>
public sealed class GeoIpService : IDisposable
{
    public const string CityFile = "dbip-city-lite.mmdb";
    public const string AsnFile = "dbip-asn-lite.mmdb";

    private Reader? _city;
    private Reader? _asn;
    private readonly object _gate = new();

    public string Status { get; private set; } = "missing";   // missing | ready | downloading | error
    public string? StatusDetail { get; private set; }
    public double Progress { get; private set; }
    public DateTime? CityDate { get; private set; }
    /// <summary>Outcome of the last download request: installed | current (nothing newer to get) | error.</summary>
    public string? LastResult { get; private set; }

    private const string EditionFile = "edition.txt";

    /// <summary>
    /// Which monthly DB-IP release is installed ("2026-12"). DB-IP publishes one each month, built in the last days of
    /// the month before; installs from before this was recorded are dated from the database's build date.
    /// </summary>
    public string? Edition
    {
        get
        {
            if (_city == null) return null;
            try
            {
                var f = Path.Combine(AppPaths.GeoDir, EditionFile);
                if (File.Exists(f) && File.ReadAllText(f).Trim() is { Length: 7 } m) return m;
            }
            catch { }
            return CityDate is { } d ? d.AddDays(4).ToString("yyyy-MM") : null;
        }
    }

    /// <summary>True when the installed edition is this month's (so there is nothing newer to download).</summary>
    public bool UpToDate => Edition is { } e && string.CompareOrdinal(e, DateTime.UtcNow.ToString("yyyy-MM")) >= 0;

    public event Action? Reloaded;

    public bool HasCity => _city != null;
    public bool HasAsn => _asn != null;

    public GeoIpService() => Open();

    private void Open()
    {
        lock (_gate)
        {
            _city?.Dispose(); _asn?.Dispose();
            _city = TryOpen(Path.Combine(AppPaths.GeoDir, CityFile));
            _asn = TryOpen(Path.Combine(AppPaths.GeoDir, AsnFile));
            if (_city != null)
            {
                Status = "ready";
                CityDate = File.GetLastWriteTime(Path.Combine(AppPaths.GeoDir, CityFile));
                try { CityDate = _city.Metadata.BuildDate.ToLocalTime(); } catch { }
            }
            else if (Status != "downloading") Status = "missing";
        }
    }

    private static Reader? TryOpen(string path)
    {
        try { return File.Exists(path) ? new Reader(path, FileAccessMode.MemoryMapped) : null; }
        catch (Exception ex) { Log.Error($"Cannot open {path}", ex); return null; }
    }

    public GeoInfo? LookupCity(IPAddress ip)
    {
        var r = _city;
        if (r == null) return null;
        try
        {
            var d = r.Find<Dictionary<string, object>>(ip);
            if (d == null) return null;
            return new GeoInfo
            {
                CountryCode = Str(d, "country", "iso_code"),
                Country = Str(d, "country", "names", "en"),
                Continent = Str(d, "continent", "code"),
                City = Str(d, "city", "names", "en"),
                Region = d.TryGetValue("subdivisions", out var subs) && subs is IList<object> l && l.Count > 0
                    ? Str(l[0] as Dictionary<string, object>, "names", "en") : null,
                Lat = Num(d, "location", "latitude"),
                Lon = Num(d, "location", "longitude"),
            };
        }
        catch { return null; }
    }

    public AsnInfo? LookupAsn(IPAddress ip)
    {
        var r = _asn;
        if (r == null) return null;
        try
        {
            var d = r.Find<Dictionary<string, object>>(ip);
            if (d == null) return null;
            long n = d.TryGetValue("autonomous_system_number", out var num) ? Convert.ToInt64(num) : 0;
            return new AsnInfo { Number = n, Org = d.TryGetValue("autonomous_system_organization", out var o) ? o?.ToString() : null };
        }
        catch { return null; }
    }

    private static object? Walk(Dictionary<string, object>? d, string[] path)
    {
        object? cur = d;
        foreach (var p in path)
        {
            if (cur is not Dictionary<string, object> dict || !dict.TryGetValue(p, out cur)) return null;
        }
        return cur;
    }

    private static string? Str(Dictionary<string, object>? d, params string[] path) => Walk(d, path)?.ToString();

    private static double? Num(Dictionary<string, object>? d, params string[] path)
    {
        var v = Walk(d, path);
        return v == null ? null : Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Where a database file lives ("city" or "asn").</summary>
    public static string FileFor(string which) => Path.Combine(AppPaths.GeoDir, which == "city" ? CityFile : AsnFile);

    /// <summary>
    /// Installs one database file sent by the main app: a companion gets its location database from the PC it is
    /// paired with instead of downloading it. The file is checked before it replaces the current one.
    /// </summary>
    public async Task InstallAsync(string which, Stream src, string? edition, CancellationToken ct)
    {
        var target = which == "city" ? CityFile : AsnFile;
        var tmp = Path.Combine(AppPaths.GeoDir, target + ".part");
        await using (var dst = File.Create(tmp)) await src.CopyToAsync(dst, ct);
        try { using var check = new Reader(tmp, FileAccessMode.MemoryMapped); _ = check.Metadata.BuildDate; }
        catch { File.Delete(tmp); throw new InvalidDataException("The location database that arrived is damaged."); }
        lock (_gate)
        {
            if (target == CityFile) { _city?.Dispose(); _city = null; }
            else { _asn?.Dispose(); _asn = null; }
            File.Move(tmp, Path.Combine(AppPaths.GeoDir, target), true);
            if (target == CityFile && edition != null) File.WriteAllText(Path.Combine(AppPaths.GeoDir, EditionFile), edition);
        }
        Open();
        LastResult = "installed";
        Reloaded?.Invoke();
    }

    /// <summary>Downloads the DB-IP Lite city + ASN databases (current month, falling back to last month).</summary>
    public async Task DownloadAsync()
    {
        if (Status == "downloading") return;
        // Only fetch a release newer than the one installed; "Update" on a current database costs nothing.
        var installed = _city != null ? Edition : null;
        var asnInstalled = _asn != null ? installed : null;
        Status = "downloading"; StatusDetail = "Starting…"; Progress = 0; LastResult = null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ReadyNetworkWatch/" + (typeof(GeoIpService).Assembly.GetName().Version?.ToString(2) ?? "1.0"));
            var asn = await FetchAsync(http, "dbip-asn-lite", AsnFile, 0, 0.1, asnInstalled);
            var city = await FetchAsync(http, "dbip-city-lite", CityFile, 0.1, 1.0, installed);
            if (city == null && asn == null)
            {
                Status = _city != null ? "ready" : "missing"; StatusDetail = null; Progress = 1; LastResult = "current";
                Log.Info($"GeoIP databases already current ({installed})");
                return;
            }
            if (city != null) File.WriteAllText(Path.Combine(AppPaths.GeoDir, EditionFile), city);
            Open();
            StatusDetail = null; LastResult = "installed";
            Log.Info($"GeoIP databases downloaded ({city ?? installed})");
            Reloaded?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("GeoIP download failed", ex);
            Status = "error"; StatusDetail = ex.Message; LastResult = "error";
            if (_city != null) Status = "ready";
        }
    }

    /// <summary>Downloads the newest release (this month's, else the last two) that is newer than
    /// <paramref name="newerThan"/>. Returns its month ("yyyy-MM"), or null when there is nothing newer.</summary>
    private async Task<string?> FetchAsync(HttpClient http, string stem, string target, double p0, double p1, string? newerThan)
    {
        Exception? last = null;
        var now = DateTime.UtcNow;
        foreach (var month in new[] { now, now.AddMonths(-1), now.AddMonths(-2) })
        {
            if (newerThan != null && string.CompareOrdinal(month.ToString("yyyy-MM"), newerThan) <= 0) return null;
            var url = $"https://download.db-ip.com/free/{stem}-{month:yyyy-MM}.mmdb.gz";
            try
            {
                StatusDetail = $"Downloading {stem} ({month:MMM yyyy})";
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                if (!resp.IsSuccessStatusCode) { last = new Exception($"{url}: HTTP {(int)resp.StatusCode}"); continue; }
                var total = resp.Content.Headers.ContentLength ?? 0;
                var tmpGz = Path.Combine(AppPaths.GeoDir, target + ".gz.part");
                await using (var src = await resp.Content.ReadAsStreamAsync())
                await using (var dst = File.Create(tmpGz))
                {
                    var buf = new byte[1 << 16];
                    long done = 0; int n;
                    while ((n = await src.ReadAsync(buf)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n));
                        done += n;
                        if (total > 0) Progress = p0 + (p1 - p0) * done / total;
                    }
                }
                StatusDetail = $"Unpacking {stem}";
                var tmp = Path.Combine(AppPaths.GeoDir, target + ".part");
                await using (var gz = new GZipStream(File.OpenRead(tmpGz), CompressionMode.Decompress))
                await using (var outF = File.Create(tmp))
                    await gz.CopyToAsync(outF);
                File.Delete(tmpGz);
                lock (_gate)
                {
                    if (target == CityFile) { _city?.Dispose(); _city = null; }
                    else { _asn?.Dispose(); _asn = null; }
                    File.Move(tmp, Path.Combine(AppPaths.GeoDir, target), true);
                }
                return month.ToString("yyyy-MM");
            }
            catch (Exception ex) { last = ex; }
        }
        throw last ?? new Exception("Download failed");
    }

    public void Dispose()
    {
        _city?.Dispose();
        _asn?.Dispose();
    }
}
