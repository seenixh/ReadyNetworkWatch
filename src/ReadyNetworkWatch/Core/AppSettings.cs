using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReadyNetworkWatch.Core;

public static class AppPaths
{
    // Before DataDir: static initializers run in the order they are written.
    /// <summary>
    /// A test copy's own data folder (testing only): --data-dir=&lt;folder&gt;, or READYNETWORKWATCH_DATA, which programs
    /// a test copy starts (Setup, and the copy Setup opens again after an update) inherit. Null for a normal copy.
    /// </summary>
    public static string? DevDataDir { get; } = Environment.GetCommandLineArgs()
        .FirstOrDefault(a => a.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase)) is { } d && d.Length > 11
        ? Path.GetFullPath(d[11..].Trim('"'))
        : Environment.GetEnvironmentVariable(DataDirVariable) is { Length: > 0 } env ? Path.GetFullPath(env) : null;

    public const string DataDirVariable = "READYNETWORKWATCH_DATA";

    public static string DataDir { get; } = ResolveDataDir();

    /// <summary>
    /// %LOCALAPPDATA%\ReadyNetworkWatch. The app used to be called Traffic Atlas: the first start after the rename moves
    /// that folder (history, settings, location database) here. If the move fails (a file in it is still open), the old
    /// folder keeps being used and the move is tried again next time.
    /// </summary>
    private static string ResolveDataDir()
    {
        // For testing: --data-dir=<folder> runs a separate copy (e.g. a main app and a companion side by side on one PC).
        if (DevDataDir is { } dev) return dev;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dir = Path.Combine(local, "ReadyNetworkWatch"), legacy = Path.Combine(local, "TrafficAtlas");
        if (!Directory.Exists(dir) && Directory.Exists(legacy))
        {
            try
            {
                Directory.Move(legacy, dir);
                foreach (var old in new[] { "trafficatlas.log", "trafficatlas.log.old" })
                    try { File.Delete(Path.Combine(dir, old)); } catch { }
            }
            catch { return legacy; }
        }
        return dir;
    }

    public static string GeoDir => Path.Combine(DataDir, "geo");
    /// <summary>WebView2's profile folder. Demo mode has its own, so a demo can run next to the real app.</summary>
    public static string WebViewDir(bool demo = false) => Path.Combine(DataDir, demo ? "WebView2-demo" : "WebView2");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    /// <summary>Where the running engine records its port and process id (the demo engine has its own).</summary>
    public static string SessionFile(bool demo = false) => Path.Combine(DataDir, demo ? "session-demo.json" : "session.json");
    public static string LogFile => Path.Combine(DataDir, "readynetworkwatch.log");
    public static string HistoryDb(bool demo) => Path.Combine(DataDir, demo ? "history-demo.db" : "history.db");
    public static string WebRoot => Path.Combine(AppContext.BaseDirectory, "wwwroot");

    public static void Ensure()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(GeoDir);
    }
}

public static class Log
{
    private static readonly object Gate = new();
    /// <summary>Which process is writing: engine or ui (both share one log file).</summary>
    public static string? Role { get; set; }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex == null ? msg : $"{msg}: {ex}");

    private static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                var fi = new FileInfo(AppPaths.LogFile);
                if (fi.Exists && fi.Length > 4_000_000)
                    File.Move(AppPaths.LogFile, AppPaths.LogFile + ".old", true);
                File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}]{(Role != null ? $" [{Role}]" : "")} {msg}{Environment.NewLine}");
            }
        }
        catch { /* logging must never throw */ }
    }
}

public sealed class WidgetSettings
{
    // Sizes are in pixels at 100% display scaling. Drag an edge or corner of the widget to resize it,
    // up to twice the old "large" size (440 x 500).
    public const int DefaultW = 400, DefaultH = 440, MinW = 240, MinH = 60, MaxW = 880, MaxH = 1000;

    public bool Visible { get; set; } = true;
    public int X { get; set; } = -1;
    public int Y { get; set; } = -1;
    public int W { get; set; }                       // 0 = default size
    public int H { get; set; }
    public string Mode { get; set; } = "top";        // top (pinned) | normal | desktop
    public bool? ShowMap { get; set; }
    public bool? ShowSpeed { get; set; }
    public bool? ShowConnections { get; set; }
    /// <summary>The five servers this PC sent the most data to / received the most from (this session).</summary>
    public bool? ShowSent { get; set; }
    public bool? ShowReceived { get; set; }
    /// <summary>A slim bar with this month's data use (and the cap, if one is set).</summary>
    public bool? ShowUsage { get; set; }
    /// <summary>The fixed size from version 1.0 (s | m | l); read once to carry its layout over.</summary>
    public string? Size { get; set; }

    public void Normalize()
    {
        if (W <= 0 || H <= 0)
            (W, H) = Size switch { "s" => (300, 132), "m" => (380, 300), "l" => (440, 500), _ => (DefaultW, DefaultH) };
        ShowMap ??= Size != "s";
        ShowSpeed ??= true;
        ShowConnections ??= Size is null or "l";
        ShowSent ??= false;
        ShowReceived ??= false;
        ShowUsage ??= true;
        Size = null;
        W = Math.Clamp(W, MinW, MaxW);
        H = Math.Clamp(H, MinH, MaxH);
        if (Mode is not ("top" or "normal" or "desktop")) Mode = "top";
    }
}

public sealed class WindowBounds
{
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public bool Maximized { get; set; }
}

public sealed class FirewallRuleRecord
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";   // app | ip
    public string Target { get; set; } = "";
    public long Created { get; set; }
}

/// <summary>
/// Opt-in lists of known-bad servers (spam, malware, botnet control). Everything is off until the user turns it on:
/// the warnings (Enabled) and each list. Nothing is downloaded until Enabled and at least one list is on.
/// </summary>
public sealed class ThreatListSettings
{
    public bool Enabled { get; set; }
    /// <summary>Spamhaus DROP: networks run by spammers and criminals (free; credit to The Spamhaus Project).</summary>
    public bool Spamhaus { get; set; }
    /// <summary>abuse.ch Feodo Tracker: botnet command-and-control servers (CC0).</summary>
    public bool Feodo { get; set; }
    /// <summary>
    /// 1 once the lists follow the all-off defaults (1.5.0). Before that both lists defaulted to on, so settings saved
    /// by an older version have them on even if the user never opened threat lists: those are turned off once.
    /// </summary>
    public int Defaults { get; set; }
    /// <summary>Lists the user adds (https only): IPs, networks (CIDR) or host names, one per line, or a hosts file.</summary>
    public List<string> CustomUrls { get; set; } = new();
}

public sealed class AppSettings
{
    public int Port { get; set; } = 47800;
    public string Token { get; set; } = "";

    public double? HomeLat { get; set; }
    public double? HomeLon { get; set; }
    public string? HomeLabel { get; set; }

    public bool ReverseDns { get; set; } = true;
    public bool HideLoopback { get; set; } = true;
    public int MinuteRetentionDays { get; set; } = 3;
    public int HourRetentionDays { get; set; } = 365;

    public int UploadAlertMbPerMin { get; set; } = 50;
    public bool AlertNewApps { get; set; } = true;
    public bool AlertNewCountries { get; set; } = true;
    public bool AlertInbound { get; set; } = true;
    public bool AlertUnsigned { get; set; } = true;
    public bool NotifyAlerts { get; set; } = true;

    public ThreatListSettings Threats { get; set; } = new();
    /// <summary>Monthly data cap in GB (0 = none). Usage counts internet traffic (not the local network).</summary>
    public double UsageCapGb { get; set; }
    /// <summary>Day of the month the billing cycle starts (1–28).</summary>
    public int UsageCycleDay { get; set; } = 1;
    public bool AlertUsage { get; set; } = true;
    /// <summary>Check once a day for a new monthly edition of the location database and install it.</summary>
    public bool GeoAutoUpdate { get; set; }
    /// <summary>Look for a new version of Ready Network Watch on GitHub a minute after start and then once a day.</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Companies (network owners) and countries to be told about (changed only through the watch/unwatch actions).</summary>
    public List<ExclusionRule> Watch { get; set; } = new();
    /// <summary>The user accepted M-Lab's data policy (internet speed tests publish the public IP address).</summary>
    public bool SpeedTestConsent { get; set; }

    public bool CloseToTray { get; set; } = true;
    public bool StartMinimized { get; set; }
    public string Theme { get; set; } = "dark";      // dark | light | system
    public string Units { get; set; } = "bytes";     // bytes | bits

    public WidgetSettings Widget { get; set; } = new();
    public WindowBounds? Dashboard { get; set; }
    public List<FirewallRuleRecord> FirewallRules { get; set; } = new();
    /// <summary>Servers, host names and apps whose traffic is ignored (changed only through the exclude/unexclude actions).</summary>
    public List<ExclusionRule> Exclusions { get; set; } = new();

    [JsonIgnore] public static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly object SaveGate = new();

    /// <summary>Raised after every save, so the window process can pick up the change.</summary>
    public static event Action? Saved;

    public static AppSettings Load()
    {
        AppSettings s;
        try
        {
            s = File.Exists(AppPaths.SettingsFile)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOpts) ?? new()
                : new();
        }
        catch (Exception ex)
        {
            Log.Error("Settings unreadable, using defaults", ex);
            s = new();
        }
        if (string.IsNullOrWhiteSpace(s.Token) || s.Token.Length < 32)
            s.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        s.Normalize();
        s.Save();
        return s;
    }

    /// <summary>Fills in missing parts and pulls values back into range (after loading, and after each change).</summary>
    public void Normalize()
    {
        Widget ??= new();
        Widget.Normalize();
        FirewallRules ??= new();
        Exclusions ??= new();
        Exclusions.RemoveAll(r => r == null || !ExclusionRule.Kinds.Contains(r.Kind) || string.IsNullOrWhiteSpace(r.Value));
        Watch ??= new();
        Watch.RemoveAll(r => r == null || r.Kind is not ("org" or "country") || string.IsNullOrWhiteSpace(r.Value));
        Threats ??= new();
        if (Threats.Defaults < 1)
        {
            // Only where the user never turned the warnings on; someone who did keeps the lists they used.
            if (!Threats.Enabled) Threats.Spamhaus = Threats.Feodo = false;
            Threats.Defaults = 1;
        }
        Threats.CustomUrls = (Threats.CustomUrls ?? new())
            .Select(u => (u ?? "").Trim())
            .Where(u => Uri.TryCreate(u, UriKind.Absolute, out var x) && x.Scheme == Uri.UriSchemeHttps)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
        UsageCycleDay = Math.Clamp(UsageCycleDay, 1, 28);
        UsageCapGb = double.IsFinite(UsageCapGb) ? Math.Clamp(UsageCapGb, 0, 1_000_000) : 0;
    }

    public void Save()
    {
        lock (SaveGate)
        {
            try
            {
                var tmp = AppPaths.SettingsFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
                File.Move(tmp, AppPaths.SettingsFile, true);
            }
            catch (Exception ex) { Log.Error("Saving settings failed", ex); }
        }
        try { Saved?.Invoke(); } catch { }
    }
}
