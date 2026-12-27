using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

    /// <summary>The product name in the installer's file details, checked before it's run.</summary>
    public const string InstallerProduct = "Ready Network Watch";

    /// <summary>A test copy: one with a data folder of its own (--data-dir, or READYNETWORKWATCH_DATA).</summary>
    public static bool IsTestCopy => AppPaths.DevDataDir != null;

    /// <summary>
    /// Test hooks: releases from READYNETWORKWATCH_UPDATE_URL (<see cref="TestFeed"/>, which may be on this PC) and test
    /// steps (<see cref="TestSetting"/>). Only in a test copy that isn't running as administrator, so the environment
    /// can never steer an elevated copy.
    /// </summary>
    private static bool TestHooks => IsTestCopy && !Elevated.Value;

    private static readonly Lazy<bool> Elevated = new(() =>
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return true; } // unknown: no test hooks
    });

    public static string? TestFeed =>
        TestHooks && Environment.GetEnvironmentVariable("READYNETWORKWATCH_UPDATE_URL") is { Length: > 0 } url ? url : null;

    /// <summary>A test copy's test steps (READYNETWORKWATCH_TEST_*): see <see cref="TestHooks"/>.</summary>
    public static string? TestSetting(string name) =>
        TestHooks && Environment.GetEnvironmentVariable("READYNETWORKWATCH_TEST_" + name) is { Length: > 0 } v ? v : null;
}

public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Sha256);

public sealed record ReleaseInfo(Version Version, string Tag, string Name, string PageUrl, DateTimeOffset? PublishedUtc,
    IReadOnlyList<ReleaseAsset> Assets, string Notes = "")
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
/// Checks GitHub Releases for a newer version, downloads its installer and verifies it: its size, the SHA-256 checksum
/// published next to it and the one GitHub reports for it, that it's the Ready Network Watch installer and that it's
/// newer. The check is an anonymous request to the public GitHub API: nothing about this PC or its traffic is sent.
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
            using var response = await _http.GetAsync(ProjectLinks.TestFeed ?? ProjectLinks.LatestReleaseApi, timeout.Token);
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

    /// <summary>Where installers are downloaded: %TEMP%\ReadyNetworkWatch-Update (a test copy uses Updates in its data folder).</summary>
    public static string DownloadFolder => ProjectLinks.IsTestCopy
        ? Path.Combine(AppPaths.DataDir, "Updates")
        : Path.Combine(Path.GetTempPath(), "ReadyNetworkWatch-Update");

    /// <summary>
    /// Downloads the installer from <paramref name="release"/> into <see cref="DownloadFolder"/> and verifies it (see
    /// the class). One downloaded and verified before is used again. Returns the path and SHA-256 of the verified file;
    /// throws with a readable message otherwise.
    /// </summary>
    public async Task<(string path, string sha256)> DownloadInstallerAsync(ReleaseInfo release, IProgress<double>? progress, CancellationToken ct = default)
    {
        var asset = release.Installer(ProjectLinks.InstallerPrefix)
                    ?? throw new InvalidOperationException($"Version {release.VersionText} has no installer to download. Get it from {release.PageUrl}");
        var checksum = release.ChecksumFor(asset);
        if (checksum == null && asset.Sha256 == null)
            throw new InvalidOperationException($"Version {release.VersionText} has no checksum for its installer, so it can't be verified. Get it from {release.PageUrl}");
        string? published = null;
        if (checksum != null)
            published = ParseSha256(await _http.GetStringAsync(checksum.DownloadUrl, ct))
                        ?? throw new InvalidOperationException("The installer's checksum file couldn't be read. Try again later.");

        var folder = DownloadFolder;
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Path.GetFileName(asset.Name));

        // Downloaded and verified before (Download and install clicked again).
        if (File.Exists(path))
        {
            try
            {
                var sha = await VerifyAsync(path, asset, published, ct);
                CheckInstallerFile(path, ProjectLinks.InstallerProduct, CurrentVersion);
                progress?.Report(1);
                return (path, sha);
            }
            catch (InvalidOperationException) { TryDelete(path); }
        }
        foreach (var old in Directory.EnumerateFiles(folder))
            if (!old.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                (old.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || old.EndsWith(".part", StringComparison.OrdinalIgnoreCase)))
                TryDelete(old); // (in use: an installer still running)

        // Into a file of this process's own, moved into place once it's complete and verified.
        var part = $"{path}.{Environment.ProcessId}.part";
        try
        {
            using (var response = await _http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? asset.Size;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None);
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
            var sha = await VerifyAsync(part, asset, published, ct);
            File.Move(part, path, overwrite: true);
            CheckInstallerFile(path, ProjectLinks.InstallerProduct, CurrentVersion);
            return (path, sha);
        }
        catch
        {
            TryDelete(part);
            TryDelete(path);
            throw;
        }
    }

    private static async Task<string> VerifyAsync(string file, ReleaseAsset asset, string? published, CancellationToken ct)
    {
        if (asset.Size > 0 && new FileInfo(file).Length != asset.Size)
            throw new InvalidOperationException("The download was incomplete. Try again.");
        var actual = await Sha256Async(file, ct);
        if (published != null && !string.Equals(published, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The downloaded installer didn't match its published checksum, so it wasn't run.");
        if (asset.Sha256 != null && !string.Equals(asset.Sha256, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The downloaded installer didn't match the checksum GitHub reports for it, so it wasn't run.");
        return actual;
    }

    /// <summary>That a downloaded file is <paramref name="product"/>'s installer (by its file details) and newer than this version.</summary>
    public static void CheckInstallerFile(string path, string product, string currentVersion)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        if (!string.Equals(info.ProductName?.Trim(), product, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The download isn't the {product} installer, so it wasn't run.");
        var version = ParseVersion(info.FileVersion) ?? ParseVersion(info.ProductVersion);
        if (version == null || !IsNewer(version, currentVersion))
            throw new InvalidOperationException("The downloaded installer isn't newer than this version, so it wasn't run.");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct = default)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }

    /// <summary>
    /// Arguments for running a downloaded installer after Download and install: its progress showing and nothing to
    /// answer, the same choice of full app or companion as now, and its log next to it. The window process that starts
    /// it adds /UPDATEPID=&lt;its process ID&gt;: Setup asks that process to close once it has administrator rights and
    /// opens Ready Network Watch again at the end, whether or not the update went in.
    /// </summary>
    public static string SetupArguments(string installerPath) =>
        $"/SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /LOG=\"{SetupLogPath(installerPath)}\" /TYPE={(AppRole.IsCompanion ? "companion" : "full")} /UPDATE=click";

    public static string SetupLogPath(string installerPath) => Path.ChangeExtension(installerPath, ".log");

    /// <summary>What an Inno Setup exit code means, for a message when an update didn't install.</summary>
    public static string DescribeSetupExit(int code) => code switch
    {
        0 => "Setup finished.",
        2 or 5 => "Setup was canceled.",
        7 => "Setup stopped before installing. Nothing was changed.",
        _ => $"Setup stopped with code {code}.",
    };

    /// <summary><see cref="DescribeSetupExit(int)"/>, plus the reason Setup gave when it stopped before installing, read from its log.</summary>
    public static string DescribeSetupExit(int code, string logPath)
    {
        var text = DescribeSetupExit(code);
        if (code is not (7 or 8)) return text;
        try
        {
            var reason = File.Exists(logPath) ? SetupStopReason(File.ReadAllLines(logPath)) : null;
            return reason == null ? text : $"Setup stopped before installing, so nothing was changed. {reason}";
        }
        catch (IOException) { return text; }
        catch (UnauthorizedAccessException) { return text; }
    }

    /// <summary>The reason Setup's log gives for stopping before it installed ("PrepareToInstall failed: …"), or null.</summary>
    public static string? SetupStopReason(IEnumerable<string> logLines)
    {
        const string marker = "PrepareToInstall failed:";
        List<string>? parts = null;
        foreach (var line in logLines)
        {
            if (LogTimeStamp.IsMatch(line))
            {
                if (parts != null) break;
                var at = line.IndexOf(marker, StringComparison.Ordinal);
                if (at >= 0) parts = [line[(at + marker.Length)..].Trim()];
            }
            else if (parts != null && line.Trim().Length > 0)
            {
                parts.Add(line.Trim());
            }
        }
        var text = parts == null ? null : string.Join(" ", parts.Where(p => p.Length > 0));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    // ---- Parsing ---------------------------------------------------------------------------------------

    /// <summary>The start of an Inno Setup log line: "2026-12-05 10:11:12.345".</summary>
    private static readonly Regex LogTimeStamp = new(@"^﻿?\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}", RegexOptions.CultureInvariant);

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
                if (string.IsNullOrEmpty(name) || !IsAllowedUrl(url)) continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                var digest = Str(a, "digest");
                var sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? ParseSha256(digest[7..]) : null;
                assets.Add(new ReleaseAsset(name, url!, size, sha));
            }
        }
        var page = Str(root, "html_url");
        DateTimeOffset? published = root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String && p.TryGetDateTimeOffset(out var d) ? d : null;
        return new ReleaseInfo(version, tag!, Str(root, "name") ?? tag!, IsAllowedUrl(page) ? page! : ProjectLinks.ReleasesUrl, published, assets,
            NotesToPlainText(Str(root, "body")));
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

    /// <summary>
    /// A release's notes (GitHub Markdown) as plain text for the Updates card: headings, bold, code marks and link
    /// targets dropped, list items as bullets, a table's rows as bullets with their cells joined, quotes unquoted.
    /// </summary>
    public static string NotesToPlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var sb = new StringBuilder();
        var lines = markdown.Replace("\r", "").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (TableSeparator.IsMatch(line)) continue;
            bool isTableRow = line.TrimStart().StartsWith('|');
            // A table's header row: the line right before its |---| separator.
            if (isTableRow && i + 1 < lines.Length && TableSeparator.IsMatch(lines[i + 1])) continue;
            if (isTableRow)
                line = "• " + string.Join(" — ", line.Trim().Trim('|').Split('|').Select(c => c.Trim()).Where(c => c.Length > 0));
            line = Heading.Replace(line, "");
            line = Bullet.Replace(line, "$1• ");
            line = MarkdownLink.Replace(line, "$1");
            line = line.Replace("**", "").Replace("__", "").Replace("`", "");
            if (line.TrimStart().StartsWith("> ")) line = line.TrimStart()[2..];
            else if (line.Trim() == ">") line = "";
            if (line.TrimStart().StartsWith("[!") && line.TrimEnd().EndsWith(']')) continue; // > [!WARNING]
            sb.Append(line).Append('\n');
        }
        return BlankRuns.Replace(sb.ToString(), "\n\n").Trim();
    }

    private static readonly Regex TableSeparator = new(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$");
    private static readonly Regex Heading = new(@"^#{1,6}\s*");
    private static readonly Regex Bullet = new(@"^(\s*)[-*]\s+");
    private static readonly Regex MarkdownLink = new(@"\[([^\]]+)\]\([^)]+\)");
    private static readonly Regex BlankRuns = new(@"(\n\s*){3,}");

    /// <summary>GitHub's own addresses; a test copy's test feed may also use this PC (127.0.0.1).</summary>
    public static bool IsAllowedUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme == Uri.UriSchemeHttps &&
            (u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
             u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
            return true;
        return ProjectLinks.TestFeed != null && u.IsLoopback && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

public enum UpdateOutcome { None, Installed, NotInstalled }

/// <summary>
/// What the update checks remember between runs (updates.json in the data folder): when GitHub was last asked, the
/// version that's skipped, the one the tray mentioned, and the one Setup was started for.
/// </summary>
public sealed class UpdateState
{
    public const string FileName = "updates.json";

    public DateTime? LastCheckUtc { get; set; }
    public string? SkipVersion { get; set; }
    public string? Announced { get; set; }
    /// <summary>The version Download and install started Setup for (cleared once the app has said how it went).</summary>
    public string? Installing { get; set; }
    public int InstallerPid { get; set; }
    public string? InstallerLog { get; set; }

    public static UpdateState Load(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(file)) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, file, overwrite: true);
    }

    public bool IsSkipped(ReleaseInfo release) => SkipVersion == release.VersionText;

    /// <summary>
    /// Called as the app starts: how the update Setup was started for went. Installed when this is that version (or
    /// newer); not installed when it isn't and Setup has finished (<paramref name="restartedBySetup"/>: Setup itself
    /// started this copy at its end), with <paramref name="reason"/> from Setup's log. None (and the record is kept)
    /// while that Setup is still running. The record is cleared once there's an answer, so it's told only once.
    /// </summary>
    public UpdateOutcome AfterStart(string currentVersion, bool restartedBySetup, Func<int, bool> setupRunning,
        out string? version, out string? reason)
    {
        version = Installing;
        reason = null;
        if (GitHubUpdates.ParseVersion(Installing) is not { } wanted) return UpdateOutcome.None;
        var outcome = UpdateOutcome.Installed;
        if (GitHubUpdates.ParseVersion(currentVersion) is { } current && current < wanted)
        {
            if (!restartedBySetup && InstallerPid > 0 && setupRunning(InstallerPid)) return UpdateOutcome.None;
            outcome = UpdateOutcome.NotInstalled;
            try
            {
                if (InstallerLog != null && File.Exists(InstallerLog))
                    reason = GitHubUpdates.SetupStopReason(File.ReadAllLines(InstallerLog));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Installing = null;
        InstallerPid = 0;
        return outcome;
    }

    /// <summary>Whether a process is a Setup started for an update (and not something else that got its ID).</summary>
    public static bool IsSetupRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.StartsWith("ReadyNetworkWatch-Setup", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// The engine's side of updates, for the full app and the companion alike. It checks GitHub a minute after start and
/// then about once a day (unless turned off), mentions a new version once in the tray, and shows it on the Updates
/// card (Settings › Updates, or the companion's window) with its notes, Download and install, Release page and Skip
/// this version. Updates are installed only when that button is clicked, because Setup needs administrator rights.
///
/// Download and install: the engine downloads and verifies the installer, then asks the window process (always the
/// user's normal rights) to start Setup, so Windows' administrator prompt appears on the user's desktop. Once Setup has
/// its rights it asks the window process to close (the event <see cref="CloseEventName"/>), which closes Ready Network
/// Watch; at the end Setup opens it again, whether or not the update went in, and the card says once how it went.
/// </summary>
public sealed class UpdateService : IDisposable
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(20);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);

    private readonly AppSettings _settings;
    private readonly UiChannel _ui;
    private readonly bool _demo;
    private readonly GitHubUpdates _gh;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();
    private readonly string _stateFile = Path.Combine(AppPaths.DataDir, UpdateState.FileName);
    private readonly UpdateState _state;
    private readonly bool _quick = ProjectLinks.TestSetting("QUICK") == "1";

    private DateTime _nextTryUtc;
    private bool _checkSoon, _checkedThisRun;
    private string? _loggedVersion;
    private bool _checking;
    private ReleaseInfo? _available;
    private string _phase = "idle";        // idle | downloading | starting | waiting | closing
    private double _progress;
    private string? _status, _problem, _updated;
    private CancellationTokenSource? _download;
    private bool _downloadCanceled;
    private bool _showCard, _afterUpdate;
    private DateTime _startingSince;

    public UpdateService(AppSettings settings, UiChannel ui, bool demo, bool restartedBySetup)
    {
        _settings = settings;
        _ui = ui;
        _demo = demo;
        _gh = new GitHubUpdates(WebServer.AppVersion);
        _state = UpdateState.Load(_stateFile);
        _nextTryUtc = DateTime.UtcNow + (_quick ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(1));
        AfterStart(restartedBySetup);
        _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(_quick ? 1 : 5), TimeSpan.FromSeconds(_quick ? 1 : 5));
    }

    public static string Product => AppRole.IsCompanion ? "Ready Network Watch Companion" : "Ready Network Watch";

    /// <summary>The event Setup sets to ask the window process (this process ID) to close for the update it started.</summary>
    public static string CloseEventName(int processId) => @"Local\ReadyNetworkWatch.UpdateClose." + processId;

    /// <summary>After an update: the window opens on the Updates card once (it says so with <see cref="CardShown"/>).</summary>
    public bool ShowCard { get { lock (_gate) return _showCard; } }

    public void CardShown() { lock (_gate) _showCard = false; }

    /// <summary>How the update Setup was started for went (see <see cref="UpdateState.AfterStart"/>).</summary>
    private void AfterStart(bool restartedBySetup)
    {
        UpdateOutcome outcome;
        string? version, reason;
        lock (_gate)
        {
            outcome = _state.AfterStart(WebServer.AppVersion, restartedBySetup, UpdateState.IsSetupRunning, out version, out reason);
            if (outcome == UpdateOutcome.None)
            {
                // Started while Setup still runs (through the sign-in task, after Setup opened the app again): wait for it.
                if (_state.Installing != null && _state.InstallerPid > 0) _ = WaitForSetupAsync(_state.InstallerPid);
                return;
            }
            if (outcome == UpdateOutcome.Installed) _updated = $"Updated to version {version}.";
            else _problem = $"Version {version} wasn't installed, so this is still version {WebServer.AppVersion}." + (reason != null ? " " + reason : "");
            _showCard = _afterUpdate = true;
            SaveState();
        }
        if (outcome == UpdateOutcome.Installed) Log.Info($"Updated to version {version}");
        else Log.Warn($"Version {version} was not installed{(reason != null ? ": " + reason : "")}. Setup's log: {_state.InstallerLog}");
    }

    private async Task WaitForSetupAsync(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(15));
        }
        catch { }
        AfterStart(restartedBySetup: true);
    }

    private void Tick()
    {
        bool due;
        lock (_gate)
        {
            if (_phase == "starting" && DateTime.UtcNow - _startingSince > TimeSpan.FromMinutes(2))
                NotStarted("The update wasn't installed: Setup couldn't be started. Try again.");
            if (_demo || _checking || _phase != "idle") return;
            var now = DateTime.UtcNow;
            if (now < _nextTryUtc && !_checkSoon) return;
            // A minute after start (so a new version found before shows again), then about once a day.
            due = _checkSoon || _settings.CheckForUpdates &&
                  (!_checkedThisRun || _state.LastCheckUtc is not { } last || last > now || now - last >= CheckEvery);
            if (!due) return;
            _checkSoon = false;
            _checkedThisRun = true;
        }
        _ = CheckAsync(manual: false);
    }

    public async Task CheckAsync(bool manual)
    {
        lock (_gate)
        {
            if (_checking || _phase is "downloading" or "starting" or "waiting" or "closing") return;
            _checking = true;
            if (manual) _problem = null;
            _status = "Checking GitHub for a new version…";
        }
        bool announce = false;
        UpdateCheckResult r;
        try { r = await _gh.CheckAsync(); }
        catch (Exception ex) { r = new(UpdateCheckOutcome.Failed, Error: ex.Message); }
        lock (_gate)
        {
            _checking = false;
            if (r.Outcome == UpdateCheckOutcome.Failed)
            {
                _nextTryUtc = DateTime.UtcNow + RetryAfter;
                _status = null;
                if (manual) _problem = r.Error ?? "The update check didn't work.";
                Log.Warn("Update check failed: " + r.Error);
                return;
            }
            _state.LastCheckUtc = DateTime.UtcNow;
            _available = r.Outcome == UpdateCheckOutcome.UpdateAvailable ? r.Release : null;
            _status = r.Outcome switch
            {
                UpdateCheckOutcome.UpToDate => "This is the newest version.",
                UpdateCheckOutcome.NoReleases => "No versions have been published on GitHub yet.",
                _ => null,                       // the new version's box says it
            };
            if (_available is { } a)
            {
                if (_loggedVersion != a.VersionText)
                {
                    _loggedVersion = a.VersionText;
                    Log.Info($"Update check: version {a.VersionText} is available (this is {WebServer.AppVersion}){(_state.IsSkipped(a) ? ", skipped" : "")}");
                }
                if (!manual && !_state.IsSkipped(a) && _state.Announced != a.VersionText)
                {
                    _state.Announced = a.VersionText;
                    announce = true;
                }
            }
            SaveState();
        }
        if (announce)
        {
            var a = r.Release!;
            _ui.Post("alert", new JsonObject
            {
                ["title"] = $"{Product} {a.VersionText} is available",
                ["detail"] = AppRole.IsCompanion ? "Open the companion's window to see what's new and install it." : "Open Settings › Updates and source code to see what's new and install it.",
                ["severity"] = "info",
                ["route"] = "#/settings?focus=updates",
            });
        }
    }

    /// <summary>Download and install, or Cancel while it downloads.</summary>
    public (bool ok, string message) InstallOrCancel()
    {
        ReleaseInfo release;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_phase == "downloading")
            {
                _downloadCanceled = true;
                _download?.Cancel();
                return (true, "Canceling the download…");
            }
            if (_demo) return (false, "Demo mode doesn't install updates. Update a normal copy of Ready Network Watch instead.");
            if (_available == null) return (false, "There's no new version to install. Check for updates first.");
            if (_phase != "idle") return (false, "The update is already being installed.");
            release = _available;
            _phase = "downloading";
            _progress = 0;
            _problem = null;
            _status = $"Downloading version {release.VersionText}…";
            _downloadCanceled = false;
            _download = cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var progress = new Progress<double>(p => { lock (_gate) _progress = p; });
                var (path, sha) = await _gh.DownloadInstallerAsync(release, progress, cts.Token);
                lock (_gate)
                {
                    _phase = "starting";
                    _startingSince = DateTime.UtcNow;
                    _progress = 1;
                    _status = "Starting Setup. Windows asks for administrator approval…";
                    _state.Installing = release.VersionText;
                    _state.InstallerLog = GitHubUpdates.SetupLogPath(path);
                    _state.InstallerPid = 0;
                    SaveState();
                }
                Log.Info($"Installing update {release.VersionText} from {path}");
                _ui.Post("runSetup", new JsonObject
                {
                    ["path"] = path, ["sha256"] = sha, ["args"] = GitHubUpdates.SetupArguments(path), ["version"] = release.VersionText,
                });
            }
            catch (OperationCanceledException) when (_downloadCanceled)
            {
                lock (_gate) { _phase = "idle"; _status = "The download was canceled."; }
            }
            catch (Exception ex)
            {
                var problem = ex switch
                {
                    InvalidOperationException => ex.Message,
                    OperationCanceledException => "The download took too long. Try again.",
                    _ => "The download didn't work. Check the internet connection and try again.",
                };
                Log.Warn($"Downloading version {release.VersionText} didn't work: {ex.Message}");
                lock (_gate) { _phase = "idle"; _status = null; _problem = problem; }
            }
            finally
            {
                lock (_gate) { if (_download == cts) _download = null; }
                cts.Dispose();
            }
        });
        return (true, $"Downloading version {release.VersionText}…");
    }

    /// <summary>What the window process reports about Setup: started (with its process ID), closing, declined or failed.</summary>
    public void SetupResult(string result, string? detail, int pid)
    {
        lock (_gate)
        {
            if (_state.Installing is not { } version) return;
            switch (result)
            {
                case "started":
                    _state.InstallerPid = pid;
                    SaveState();
                    _phase = "waiting";
                    _status = "Waiting for Windows' administrator approval…";
                    return;
                case "closing":
                    _phase = "closing";
                    _status = $"Setup is installing version {version}. {Product} closes now and opens again when it's done.";
                    Log.Info("Setup asked the app to close for the update");
                    return;
                case "declined":
                    NotStarted("The update wasn't installed: Windows' administrator prompt was declined.");
                    return;
                default:
                    NotStarted("The update wasn't installed. " + (detail ?? "Setup could not be started."));
                    return;
            }
        }
    }

    private void NotStarted(string problem)
    {
        _problem = problem;
        _status = null;
        _phase = "idle";
        _state.Installing = null;
        _state.InstallerPid = 0;
        SaveState();
        Log.Warn(problem);
    }

    /// <summary>Skip this version, or don't skip it after all.</summary>
    public void ToggleSkip()
    {
        lock (_gate)
        {
            if (_available is not { } a) return;
            _state.SkipVersion = _state.IsSkipped(a) ? null : a.VersionText;
            SaveState();
            Log.Info(_state.SkipVersion != null ? $"Skipping version {a.VersionText}" : $"Not skipping version {a.VersionText} any more");
        }
    }

    /// <summary>Automatic checks were just turned on: check soon rather than a day after the last one.</summary>
    public void Nudge() { lock (_gate) _checkSoon = true; }

    private void SaveState()
    {
        try { _state.Save(_stateFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn("Could not save updates.json: " + ex.Message); }
    }

    private string HowText => AppRole.IsCompanion
        ? "Download and install gets the new installer from GitHub and checks it. After Windows' administrator prompt, Setup closes the companion, installs the update with its progress showing and opens it again here. Pairings and history are kept."
        : "Download and install gets the new installer from GitHub and checks it. After Windows' administrator prompt, Setup closes Ready Network Watch, installs the update with its progress showing and opens it again here. History, settings and paired PCs are kept.";

    /// <summary>The Updates card's state (GET /api/update).</summary>
    public object State()
    {
        lock (_gate)
        {
            var a = _available;
            return new
            {
                product = Product,
                current = WebServer.AppVersion,
                auto = _settings.CheckForUpdates,
                demo = _demo,
                checking = _checking,
                lastChecked = _state.LastCheckUtc is { } c ? new DateTimeOffset(DateTime.SpecifyKind(c, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : (long?)null,
                status = _status,
                problem = _problem,
                updated = _updated,
                afterUpdate = _afterUpdate,
                available = a == null ? null : new
                {
                    version = a.VersionText, name = a.Name, url = a.PageUrl,
                    published = a.PublishedUtc?.ToUnixTimeMilliseconds(),
                    size = a.Installer(ProjectLinks.InstallerPrefix)?.Size,
                    notes = a.Notes,
                    skipped = _state.IsSkipped(a),
                },
                phase = _phase,
                progress = _progress,
                how = HowText,
                repo = ProjectLinks.RepositoryUrl, releases = ProjectLinks.ReleasesUrl, issues = ProjectLinks.IssuesUrl,
            };
        }
    }

    /// <summary>Updates for a saved log.</summary>
    public LogFact LogFact()
    {
        lock (_gate)
            return new("Updates", $"automatic checks {(_settings.CheckForUpdates ? "on" : "off")}, "
                + (_state.LastCheckUtc is { } at ? $"last checked {DateTime.SpecifyKind(at, DateTimeKind.Utc).ToLocalTime():yyyy-MM-dd HH:mm}" : "not checked yet")
                + (_available is { } a ? $", version {a.VersionText} is available{(_state.IsSkipped(a) ? " (skipped)" : "")}" : "")
                + (_problem != null ? $", problem: {_problem}" : ""));
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate) _download?.Cancel();
    }
}
