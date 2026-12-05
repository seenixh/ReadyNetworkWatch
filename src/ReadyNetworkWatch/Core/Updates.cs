using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReadyNetworkWatch.Remote;
using ReadyNetworkWatch.Web;

namespace ReadyNetworkWatch.Core;

/// <summary>Where the project lives.</summary>
public static class ProjectLinks
{
    public const string RepositoryUrl = "https://github.com/seenixh/ReadyNetworkWatch";
    public const string ReleasesUrl = RepositoryUrl + "/releases";
    public const string IssuesUrl = RepositoryUrl + "/issues";
    public const string LatestReleaseApi = "https://api.github.com/repos/seenixh/ReadyNetworkWatch/releases/latest";

    /// <summary>Installer file name in a release: ReadyNetworkWatch-Setup-1.2.3.exe, with ReadyNetworkWatch-Setup-1.2.3.exe.sha256 next to it.
    /// One installer serves both the full app and the companion.</summary>
    public const string InstallerPrefix = "ReadyNetworkWatch-Setup-";
}

public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Sha256);

public sealed record ReleaseInfo(Version Version, string Tag, string Name, string PageUrl, DateTimeOffset? PublishedUtc, IReadOnlyList<ReleaseAsset> Assets)
{
    public string VersionText => GitHubUpdates.Format(Version);

    public ReleaseAsset? Installer(string prefix) => Assets.FirstOrDefault(a =>
        a.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    public ReleaseAsset? ChecksumFor(ReleaseAsset installer) =>
        Assets.FirstOrDefault(a => a.Name.Equals(installer.Name + ".sha256", StringComparison.OrdinalIgnoreCase));
}

public enum UpdateCheckOutcome { UpToDate, UpdateAvailable, NoReleases, Failed }

public sealed record UpdateCheckResult(UpdateCheckOutcome Outcome, ReleaseInfo? Release = null, string? Error = null);

/// <summary>
/// Checks GitHub Releases for a newer version, downloads its installer and verifies it against the SHA-256 checksum
/// published next to it (and GitHub's own digest of the file, when it reports one). The check is an anonymous
/// request to the public GitHub API: nothing about this PC or its traffic is sent.
/// </summary>
public sealed class GitHubUpdates
{
    private readonly HttpClient _http;

    public GitHubUpdates(string currentVersion)
    {
        CurrentVersion = currentVersion;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ReadyNetworkWatch-Updater/{Format(ParseVersion(currentVersion) ?? new Version(0, 0))}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public string CurrentVersion { get; }

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.GetAsync(ProjectLinks.LatestReleaseApi, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return new(UpdateCheckOutcome.NoReleases);
            if (!response.IsSuccessStatusCode)
                return new(UpdateCheckOutcome.Failed, Error: $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            var release = Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (release == null) return new(UpdateCheckOutcome.Failed, Error: "GitHub's answer didn't name a version.");
            return IsNewer(release.Version, CurrentVersion)
                ? new(UpdateCheckOutcome.UpdateAvailable, release)
                : new(UpdateCheckOutcome.UpToDate, release);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return new(UpdateCheckOutcome.Failed, Error: "Couldn't reach GitHub. Check the internet connection and try again.");
        }
    }

    /// <summary>
    /// Downloads the installer from <paramref name="release"/> into %TEMP%\ReadyNetworkWatch-Update and verifies it.
    /// Returns the path and SHA-256 of the verified file; throws with a readable message otherwise.
    /// </summary>
    public async Task<(string path, string sha256)> DownloadInstallerAsync(ReleaseInfo release, IProgress<double>? progress, CancellationToken ct = default)
    {
        var asset = release.Installer(ProjectLinks.InstallerPrefix)
                    ?? throw new InvalidOperationException($"Version {release.VersionText} has no installer to download. Get it from {release.PageUrl}");
        var checksum = release.ChecksumFor(asset);
        if (checksum == null && asset.Sha256 == null)
            throw new InvalidOperationException($"Version {release.VersionText} has no checksum for its installer, so it can't be verified. Get it from {release.PageUrl}");

        var folder = Path.Combine(Path.GetTempPath(), "ReadyNetworkWatch-Update");
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder, "*.exe"))
            try { File.Delete(old); } catch { /* in use: an installer still running */ }
        var path = Path.Combine(folder, Path.GetFileName(asset.Name));

        using (var response = await _http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? asset.Size;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
            }
        }

        try
        {
            if (asset.Size > 0 && new FileInfo(path).Length != asset.Size)
                throw new InvalidOperationException("The download was incomplete. Try again.");
            var actual = await Sha256Async(path, ct);
            if (checksum != null)
            {
                var expected = ParseSha256(await _http.GetStringAsync(checksum.DownloadUrl, ct));
                if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The downloaded installer didn't match its published checksum, so it wasn't run.");
            }
            if (asset.Sha256 != null && !string.Equals(asset.Sha256, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The downloaded installer didn't match the checksum GitHub reports for it, so it wasn't run.");
            return (path, actual);
        }
        catch
        {
            try { File.Delete(path); } catch { }
            throw;
        }
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct = default)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }

    /// <summary>Arguments for running a downloaded installer: no wizard pages (it shows its progress), the same
    /// choice of full app or companion as now, and Ready Network Watch started again afterwards.</summary>
    public static string SetupArguments(string installerPath) =>
        $"/SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH=1 /TYPE={(AppRole.IsCompanion ? "companion" : "full")} /LOG=\"{Path.ChangeExtension(installerPath, ".log")}\"";

    // ---- Parsing ---------------------------------------------------------------------------------------

    public static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = Str(root, "tag_name");
        var version = ParseVersion(tag);
        if (version == null) return null;
        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in list.EnumerateArray())
            {
                var name = Str(a, "name");
                var url = Str(a, "browser_download_url");
                if (string.IsNullOrEmpty(name) || !IsGitHubUrl(url)) continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                var digest = Str(a, "digest");
                var sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? ParseSha256(digest[7..]) : null;
                assets.Add(new ReleaseAsset(name, url!, size, sha));
            }
        }
        var page = Str(root, "html_url");
        DateTimeOffset? published = root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String && p.TryGetDateTimeOffset(out var d) ? d : null;
        return new ReleaseInfo(version, tag!, Str(root, "name") ?? tag!, IsGitHubUrl(page) ? page! : ProjectLinks.ReleasesUrl, published, assets);
    }

    /// <summary>"v1.2.3", "1.2", "1.2.3-beta" → 1.2.3.0 style versions; null if there's no number.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().TrimStart('v', 'V');
        var end = t.IndexOfAny(['-', '+', ' ']);
        if (end >= 0) t = t[..end];
        if (!Version.TryParse(t.Contains('.') ? t : t + ".0", out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
    }

    public static bool IsNewer(Version candidate, string current) =>
        ParseVersion(current) is not { } now || ParseVersion(candidate.ToString())! > now;

    /// <summary>1.2.0.0 → "1.2.0"; 1.2.3.4 → "1.2.3.4".</summary>
    public static string Format(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

    /// <summary>The first 64-character hex string in a .sha256 file ("hash  file.exe" or just the hash).</summary>
    public static string? ParseSha256(string? text)
    {
        if (text == null) return null;
        foreach (var part in text.Split([' ', '\t', '\r', '\n', '*'], StringSplitOptions.RemoveEmptyEntries))
            if (part.Length == 64 && part.All(Uri.IsHexDigit)) return part.ToLowerInvariant();
        return null;
    }

    private static bool IsGitHubUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        (u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
         u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// The engine's side of updates, for the full app and the companion alike: a check a minute after start and then once a
/// day (unless turned off in Settings › Updates), a tray notification once per new version, and installing on request.
/// The engine downloads and verifies the installer; the window process starts it, so Windows' administrator prompt
/// appears on the user's desktop and Setup isn't tied to the elevated engine, which it closes. Setup updates
/// the program and starts it again.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly UiChannel _ui;
    private readonly bool _demo;
    private readonly GitHubUpdates _gh;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();
    private DateTime _due = DateTime.UtcNow.AddMinutes(1);
    private string? _notified;

    // State shown by GET /api/update.
    private ReleaseInfo? _available;
    private UpdateCheckOutcome? _outcome;
    private string? _error;
    private DateTime? _checkedAt;
    private bool _checking;
    private string _phase = "idle";        // idle | downloading | starting | started | failed
    private double _progress;
    private string? _message;

    public UpdateService(AppSettings settings, UiChannel ui, bool demo)
    {
        _settings = settings;
        _ui = ui;
        _demo = demo;
        _gh = new GitHubUpdates(WebServer.AppVersion);
        _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1));
    }

    private void Tick()
    {
        if (_demo || !_settings.CheckForUpdates || _checking || _phase is "downloading" or "starting" || DateTime.UtcNow < _due) return;
        _ = CheckAsync(manual: false);
    }

    public async Task CheckAsync(bool manual)
    {
        lock (_gate)
        {
            if (_checking) return;
            _checking = true;
            _due = DateTime.UtcNow.AddHours(24);
        }
        try
        {
            var r = await _gh.CheckAsync();
            lock (_gate)
            {
                _checkedAt = DateTime.UtcNow;
                _outcome = r.Outcome;
                _error = r.Outcome == UpdateCheckOutcome.Failed ? r.Error : null;
                if (r.Outcome != UpdateCheckOutcome.Failed) _available = r.Outcome == UpdateCheckOutcome.UpdateAvailable ? r.Release : null;
                if (_phase is "failed" or "started" && r.Outcome != UpdateCheckOutcome.Failed) { _phase = "idle"; _message = null; }
            }
            switch (r.Outcome)
            {
                case UpdateCheckOutcome.UpdateAvailable:
                    Log.Info($"Update check: version {r.Release!.VersionText} is available (this is {WebServer.AppVersion})");
                    if (!manual && _notified != r.Release.VersionText)
                    {
                        _notified = r.Release.VersionText;
                        var who = AppRole.IsCompanion ? "Ready Network Watch Companion" : "Ready Network Watch";
                        _ui.Post("alert", new JsonObject
                        {
                            ["title"] = $"{who} {r.Release.VersionText} is available",
                            ["detail"] = AppRole.IsCompanion ? "Open the companion window to install it." : "Open Settings › Updates to install it.",
                            ["severity"] = "info",
                            ["route"] = "#/settings?focus=updates",
                        });
                    }
                    break;
                case UpdateCheckOutcome.Failed:
                    if (manual) Log.Warn("Update check failed: " + r.Error);
                    break;
            }
        }
        finally
        {
            lock (_gate) _checking = false;
        }
    }

    /// <summary>Downloads and verifies the new version, then asks the window process to start Setup.</summary>
    public (bool ok, string message) Install()
    {
        ReleaseInfo release;
        lock (_gate)
        {
            if (_demo) return (false, "Demo mode doesn't install updates. Update a normal copy of Ready Network Watch instead.");
            if (_available == null) return (false, "There's no new version to install. Check for updates first.");
            if (_phase is "downloading" or "starting") return (false, "The update is already being installed.");
            release = _available;
            _phase = "downloading"; _progress = 0; _message = $"Downloading version {release.VersionText}…";
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var progress = new Progress<double>(p => { lock (_gate) _progress = p; });
                var (path, sha) = await _gh.DownloadInstallerAsync(release, progress);
                lock (_gate) { _phase = "starting"; _progress = 1; _message = "Starting Setup. Windows asks for permission first."; }
                Log.Info($"Installing update {release.VersionText} from {path}");
                _ui.Post("runSetup", new JsonObject { ["path"] = path, ["sha256"] = sha, ["args"] = GitHubUpdates.SetupArguments(path), ["version"] = release.VersionText });
            }
            catch (Exception ex)
            {
                Log.Error("Update download failed", ex);
                lock (_gate) { _phase = "failed"; _message = "The update wasn't installed. " + ex.Message; }
            }
        });
        return (true, $"Downloading version {release.VersionText}…");
    }

    /// <summary>What happened when the window process tried to start Setup.</summary>
    public void SetupResult(string result, string? detail)
    {
        lock (_gate)
        {
            (_phase, _message) = result switch
            {
                "started" => ("started", "Setup is installing the update. Ready Network Watch closes and starts again when it's done."),
                "declined" => ("failed", "The update wasn't installed: Windows' administrator prompt was declined."),
                _ => ("failed", "The update wasn't installed. " + (detail ?? "Setup could not be started.")),
            };
        }
        if (result != "started") Log.Warn("Update setup did not start: " + result + " " + detail);
    }

    public object State()
    {
        lock (_gate)
        {
            return new
            {
                current = WebServer.AppVersion,
                auto = _settings.CheckForUpdates,
                demo = _demo,
                checking = _checking,
                checkedAt = _checkedAt is { } c ? new DateTimeOffset(c).ToUnixTimeMilliseconds() : (long?)null,
                outcome = _outcome switch
                {
                    UpdateCheckOutcome.UpToDate => "upToDate", UpdateCheckOutcome.UpdateAvailable => "available",
                    UpdateCheckOutcome.NoReleases => "none", UpdateCheckOutcome.Failed => "failed", _ => null,
                },
                error = _error,
                available = _available == null ? null : new
                {
                    version = _available.VersionText, name = _available.Name, url = _available.PageUrl,
                    published = _available.PublishedUtc?.ToUnixTimeMilliseconds(),
                    size = _available.Installer(ProjectLinks.InstallerPrefix)?.Size,
                },
                phase = _phase, progress = _progress, message = _message,
                repo = ProjectLinks.RepositoryUrl, releases = ProjectLinks.ReleasesUrl, issues = ProjectLinks.IssuesUrl,
            };
        }
    }

    /// <summary>Automatic checks were just turned on: check soon rather than a day after the last one.</summary>
    public void Nudge() { lock (_gate) _due = DateTime.UtcNow; }

    public void Dispose() => _timer.Dispose();
}
