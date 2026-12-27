using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ReadyNetworkWatch.Core;

/// <summary>
/// The app's log: starts and stops, errors and crashes with their details, and warnings. Personal details are masked
/// before a line is written (<see cref="PrivacyMask"/>). The engine and the window process share one file.
/// </summary>
public static partial class Log
{
    private const long MaxBytes = 4_000_000;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTime at, int more)> Recent = new(StringComparer.Ordinal);

    /// <summary>Which process is writing: engine or ui (both share one log file).</summary>
    public static string? Role { get; set; }

    /// <summary>The older part of the log, then the current one.</summary>
    public static string[] Files => new[] { AppPaths.LogFile + ".old", AppPaths.LogFile };

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex == null ? msg : $"{msg}: {ex}");

    /// <summary>A start: what started, the app's version and Windows'.</summary>
    public static void Start(string what) => Info($"{what}. {SystemInfo.Describe}");

    private static void Write(string level, string msg)
    {
        try
        {
            var text = PrivacyMask.Mask(msg);
            lock (Gate)
            {
                if (level != "INFO" && IsRepeat(level + text, ref text)) return;
                // Only one of the two processes starts a new file, so they can't both move it.
                if (Role != "ui" && new FileInfo(AppPaths.LogFile) is { Exists: true, Length: > MaxBytes })
                    File.Move(AppPaths.LogFile, AppPaths.LogFile + ".old", true);
                Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}]{(Role != null ? $" [{Role}]" : "")} {text}{Environment.NewLine}");
            }
        }
        catch { /* logging must never throw */ }
    }

    /// <summary>A problem that comes back every second is written once a minute, with how often it happened in between.</summary>
    private static bool IsRepeat(string key, ref string text)
    {
        var now = DateTime.UtcNow;
        if (Recent.TryGetValue(key, out var last))
        {
            if (now - last.at < TimeSpan.FromMinutes(1)) { Recent[key] = (last.at, last.more + 1); return true; }
            if (last.more > 0) text += $" (and {last.more} more time{(last.more == 1 ? "" : "s")} since {last.at.ToLocalTime():HH:mm:ss})";
        }
        if (Recent.Count > 200) Recent.Clear();
        Recent[key] = (now, 0);
        return false;
    }

    private static void Append(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line);
        for (int i = 0; ; i++)
        {
            try
            {
                using var f = new FileStream(AppPaths.LogFile, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
                f.Write(bytes);
                return;
            }
            catch (IOException) when (i < 20) { Thread.Sleep(10); }           // the other process is writing
        }
    }

    /// <summary>
    /// Masks the lines versions before 1.8.0 wrote (those had PC names and addresses in them). True when it's done, or
    /// there was nothing to do.
    /// </summary>
    public static bool MaskOlderLines()
    {
        try
        {
            lock (Gate)
                foreach (var file in Files.Where(File.Exists))
                {
                    var text = File.ReadAllText(file);
                    var masked = MaskOlder(text);
                    if (masked == text) continue;
                    File.WriteAllText(file + ".tmp", masked, new UTF8Encoding(false));
                    File.Move(file + ".tmp", file, true);
                }
            return true;
        }
        catch (Exception ex) { Warn("Could not mask the older log lines: " + ex.Message); return false; }
    }

    /// <summary>Older lines named PCs outright, also ones that were removed since and that nothing else knows any more.</summary>
    internal static string MaskOlder(string text) => PrivacyMask.Mask(OlderNamesRegex().Replace(text, m =>
    {
        var line = m.Value;
        foreach (var g in m.Groups.Values.Where(g => g.Success && g.Name is "pc" or "at").OrderByDescending(g => g.Index))
            line = line[..(g.Index - m.Index)] + PrivacyMask.Pc(g.Value) + line[(g.Index - m.Index + g.Length)..];
        return line;
    }));

    [GeneratedRegex(@"(?<=\] )(?:Paired PC (?<pc>[^<\r\n]+?) (?:is online \((?<at>[^<\r\n]+?)\)|isn't answering at (?<at>[^<\r\n]+?): |moved from (?<at>[^<\r\n]+?) to )|Paired with (?<pc>[^<\r\n]+) at (?<at>[^<\r\n]+)"
        + @"|Pairing with (?<pc>[^<\r\n]+?) failed: |Removed paired PC (?<pc>[^<\r\n]+)|Sen(?:t|ding) the location database (?:\([^)\r\n]*\) )?to (?<pc>[^<\r\n]+?)(?= failed: |\r|\n|$)"
        + @"|Companion: (?:paired with (?<pc>[^<\r\n]+) \(|received the location database \([^)\r\n]*\) from (?<pc>[^<\r\n]+)|(?<pc>[^<\r\n]+) removed itself))")]
    private static partial Regex OlderNamesRegex();
}

/// <summary>What a log needs to say about the app and Windows.</summary>
public static class SystemInfo
{
    /// <summary>For example "Windows 11 Pro 25H2 (build 26200.1234), 64-bit".</summary>
    public static string Windows { get; } = ReadWindows();

    public static bool IsAdministrator
    {
        get
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    /// <summary>"Version 1.8.0 on Windows 11 …, .NET 10.0.1, as administrator".</summary>
    public static string Describe =>
        $"Version {Web.WebServer.AppVersion} on {Windows}, .NET {Environment.Version}, {(IsAdministrator ? "as administrator" : "without administrator rights")}";

    private static string ReadWindows()
    {
        var arch = RuntimeInformation.OSArchitecture switch { Architecture.X64 => "64-bit", Architecture.Arm64 => "ARM64", var a => a.ToString() };
        var build = Environment.OSVersion.Version.Build;
        try
        {
            using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = nt?.GetValue("ProductName") as string ?? "Windows";
            if (build >= 22000) product = product.Replace("Windows 10", "Windows 11", StringComparison.Ordinal);   // Windows 11 still says 10 here
            var release = nt?.GetValue("DisplayVersion") as string;
            var patch = nt?.GetValue("UBR") is int u ? "." + u : "";
            return $"{product}{(string.IsNullOrEmpty(release) ? "" : " " + release)} (build {build}{patch}), {arch}";
        }
        catch { return $"Windows (build {build}), {arch}"; }
    }
}
