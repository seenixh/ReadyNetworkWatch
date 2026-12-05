using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace ReadyNetworkWatch.Core;

/// <summary>Windows Firewall rules created from the UI ("block this app / IP"). Requires admin rights.</summary>
public static class Firewall
{
    public static (bool ok, string message) Run(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi)!;
            var output = (p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim();
            p.WaitForExit(15000);
            return (p.ExitCode == 0, output);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static string Clean(string s) => new string(s.Where(ch => ch != '"' && !char.IsControl(ch)).ToArray());

    public static (bool ok, string message, FirewallRuleRecord? rule) BlockApp(string appKey, string path)
    {
        var name = $"Ready Network Watch - block {Clean(appKey)}";
        var p = Clean(path);
        var r1 = Run($"advfirewall firewall add rule name=\"{name}\" dir=out action=block program=\"{p}\" enable=yes");
        if (!r1.ok) return (false, r1.message, null);
        Run($"advfirewall firewall add rule name=\"{name}\" dir=in action=block program=\"{p}\" enable=yes");
        return (true, "Blocked", new FirewallRuleRecord { Name = name, Kind = "app", Target = appKey, Created = NetUtil.NowMs() });
    }

    public static (bool ok, string message, FirewallRuleRecord? rule) BlockIp(string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var parsed)) return (false, "Invalid IP address", null);
        var name = $"Ready Network Watch - block {parsed}";
        var r1 = Run($"advfirewall firewall add rule name=\"{name}\" dir=out action=block remoteip={parsed} enable=yes");
        if (!r1.ok) return (false, r1.message, null);
        Run($"advfirewall firewall add rule name=\"{name}\" dir=in action=block remoteip={parsed} enable=yes");
        return (true, "Blocked", new FirewallRuleRecord { Name = name, Kind = "ip", Target = parsed.ToString(), Created = NetUtil.NowMs() });
    }

    /// <summary>Rules this app made: "Ready Network Watch - block …", or "Traffic Atlas - block …" from before the rename.</summary>
    public static bool IsOurs(string ruleName) => ruleName.StartsWith("Ready Network Watch - ") || ruleName.StartsWith("Traffic Atlas - ");

    public static (bool ok, string message) Remove(string ruleName)
    {
        if (!IsOurs(ruleName)) return (false, "Only rules created by Ready Network Watch can be removed here");
        return Run($"advfirewall firewall delete rule name=\"{Clean(ruleName)}\"");
    }
}

/// <summary>Start-with-Windows: an elevated scheduled task when running as admin (no UAC prompt at logon), else the Run key.</summary>
public static class Startup
{
    private const string TaskName = "Ready Network Watch", RunValue = "ReadyNetworkWatch";
    // Before the rename the app was "Traffic Atlas": its task and Run value are removed whenever startup changes.
    private const string LegacyTaskName = "Traffic Atlas", LegacyRunValue = "TrafficAtlas";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static string Exe => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ReadyNetworkWatch.exe");

    public static string State()
    {
        if (Schtasks($"/Query /TN \"{TaskName}\"").ok) return "task";
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunValue) != null ? "run" : "off";
    }

    public static (bool ok, string message) Enable(bool elevated)
    {
        Disable();
        if (elevated)
        {
            var r = Schtasks($"/Create /F /TN \"{TaskName}\" /TR \"\\\"{Exe}\\\" --minimized\" /SC ONLOGON /RL HIGHEST /DELAY 0000:20");
            if (r.ok)
            {
                FixTask();
                return (true, "Ready Network Watch will start with Windows with full capture (as administrator).");
            }
        }
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        k.SetValue(RunValue, $"\"{Exe}\" --minimized");
        return (true, elevated ? "Scheduled task failed; using the standard startup entry (limited mode)."
                               : "Ready Network Watch will start with Windows (limited mode — run as administrator once and re-enable for full capture).");
    }

    /// <summary>
    /// A task made with schtasks gets Windows' defaults: it is stopped after 3 days, doesn't start while a laptop runs on
    /// battery, and is stopped when it switches to battery. Ready Network Watch should run for as long as you're signed
    /// in, on any power, so this lifts those three limits (leaving the rest of the task alone). Needs administrator
    /// rights: the task runs with highest privileges. Used by Start with Windows, by Setup (--fix-startup-task) and at
    /// each elevated start, which repairs tasks made by older versions. True when the task has no limits (now or already).
    /// </summary>
    public static bool FixTask(string name = TaskName)
    {
        try
        {
            if (Type.GetTypeFromProgID("Schedule.Service") is not { } type) return false;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic folder = service.GetFolder("\\");
            dynamic task;
            try { task = folder.GetTask(name); }
            catch (System.Runtime.InteropServices.COMException) { return false; }   // no such task
            dynamic definition = task.Definition;
            dynamic settings = definition.Settings;
            if ((string)settings.ExecutionTimeLimit == "PT0S" && !(bool)settings.DisallowStartIfOnBatteries && !(bool)settings.StopIfGoingOnBatteries)
                return true;
            settings.ExecutionTimeLimit = "PT0S";              // no time limit (the default is 3 days)
            settings.DisallowStartIfOnBatteries = false;
            settings.StopIfGoingOnBatteries = false;
            const int TaskUpdate = 4, LogonInteractiveToken = 3;
            folder.RegisterTaskDefinition(name, definition, TaskUpdate, null, null, LogonInteractiveToken, null);
            Log.Info($"Sign-in task \"{name}\": removed the 3-day time limit and the battery conditions");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not update the sign-in task \"{name}\": {ex.Message}");
            return false;
        }
    }

    /// <summary>Starts the elevated sign-in task now (no permission prompt). False if there is no such task.</summary>
    public static bool RunTask() => Schtasks($"/Run /TN \"{TaskName}\"").ok;

    public static void Disable()
    {
        Schtasks($"/Delete /F /TN \"{TaskName}\"");
        Schtasks($"/Delete /F /TN \"{LegacyTaskName}\"");
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
        k?.DeleteValue(RunValue, false);
        k?.DeleteValue(LegacyRunValue, false);
    }

    private static (bool ok, string output) Schtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode == 0, o);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}

/// <summary>A first guess at the user's location from the Windows time zone, so arcs have a starting point.</summary>
public static class HomeGuess
{
    private static readonly Dictionary<string, (double lat, double lon, string label)> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Eastern Standard Time"] = (40.71, -74.01, "New York area"),
        ["US Eastern Standard Time"] = (39.77, -86.16, "Indianapolis area"),
        ["Central Standard Time"] = (41.88, -87.63, "Chicago area"),
        ["Mountain Standard Time"] = (39.74, -104.99, "Denver area"),
        ["US Mountain Standard Time"] = (33.45, -112.07, "Phoenix area"),
        ["Pacific Standard Time"] = (34.05, -118.24, "Los Angeles area"),
        ["Alaskan Standard Time"] = (61.22, -149.90, "Anchorage area"),
        ["Hawaiian Standard Time"] = (21.31, -157.86, "Honolulu area"),
        ["Atlantic Standard Time"] = (44.65, -63.57, "Halifax area"),
        ["Newfoundland Standard Time"] = (47.56, -52.71, "St. John's area"),
        ["Canada Central Standard Time"] = (50.45, -104.61, "Regina area"),
        ["Central Standard Time (Mexico)"] = (19.43, -99.13, "Mexico City area"),
        ["SA Pacific Standard Time"] = (4.71, -74.07, "Bogotá area"),
        ["E. South America Standard Time"] = (-23.55, -46.63, "São Paulo area"),
        ["Argentina Standard Time"] = (-34.60, -58.38, "Buenos Aires area"),
        ["Pacific SA Standard Time"] = (-33.45, -70.67, "Santiago area"),
        ["GMT Standard Time"] = (51.51, -0.13, "London area"),
        ["Greenwich Standard Time"] = (5.60, -0.19, "Accra area"),
        ["W. Europe Standard Time"] = (52.52, 13.40, "Berlin area"),
        ["Romance Standard Time"] = (48.86, 2.35, "Paris area"),
        ["Central Europe Standard Time"] = (47.50, 19.04, "Budapest area"),
        ["Central European Standard Time"] = (52.23, 21.01, "Warsaw area"),
        ["E. Europe Standard Time"] = (47.01, 28.86, "Chișinău area"),
        ["FLE Standard Time"] = (60.17, 24.94, "Helsinki area"),
        ["GTB Standard Time"] = (37.98, 23.73, "Athens area"),
        ["Russian Standard Time"] = (55.76, 37.62, "Moscow area"),
        ["Turkey Standard Time"] = (41.01, 28.98, "Istanbul area"),
        ["Israel Standard Time"] = (31.77, 35.21, "Jerusalem area"),
        ["Egypt Standard Time"] = (30.04, 31.24, "Cairo area"),
        ["South Africa Standard Time"] = (-26.20, 28.05, "Johannesburg area"),
        ["W. Central Africa Standard Time"] = (6.52, 3.38, "Lagos area"),
        ["E. Africa Standard Time"] = (-1.29, 36.82, "Nairobi area"),
        ["Arabian Standard Time"] = (25.20, 55.27, "Dubai area"),
        ["Arab Standard Time"] = (24.71, 46.68, "Riyadh area"),
        ["Iran Standard Time"] = (35.69, 51.39, "Tehran area"),
        ["Pakistan Standard Time"] = (24.86, 67.01, "Karachi area"),
        ["India Standard Time"] = (19.08, 72.88, "Mumbai area"),
        ["Bangladesh Standard Time"] = (23.81, 90.41, "Dhaka area"),
        ["SE Asia Standard Time"] = (13.76, 100.50, "Bangkok area"),
        ["Singapore Standard Time"] = (1.35, 103.82, "Singapore"),
        ["China Standard Time"] = (31.23, 121.47, "Shanghai area"),
        ["Taipei Standard Time"] = (25.03, 121.57, "Taipei area"),
        ["Tokyo Standard Time"] = (35.68, 139.65, "Tokyo area"),
        ["Korea Standard Time"] = (37.57, 126.98, "Seoul area"),
        ["W. Australia Standard Time"] = (-31.95, 115.86, "Perth area"),
        ["Cen. Australia Standard Time"] = (-34.93, 138.60, "Adelaide area"),
        ["AUS Eastern Standard Time"] = (-33.87, 151.21, "Sydney area"),
        ["E. Australia Standard Time"] = (-27.47, 153.03, "Brisbane area"),
        ["New Zealand Standard Time"] = (-36.85, 174.76, "Auckland area"),
    };

    public static (double lat, double lon, string label) Guess()
    {
        var id = TimeZoneInfo.Local.Id;
        if (Zones.TryGetValue(id, out var z)) return z;
        var offset = TimeZoneInfo.Local.BaseUtcOffset.TotalHours;
        return (30, offset * 15, "Approximate (time zone)");
    }
}
