using System.Text;
using System.Text.RegularExpressions;
using ReadyNetworkWatch.Remote;

namespace ReadyNetworkWatch.Core;

/// <summary>One line of the summary at the top of a saved log file.</summary>
public sealed record LogFact(string Name, string Value);

/// <summary>
/// "Save logs…": the log and what is needed to make sense of it, in one text file. Everything is masked
/// (<see cref="PrivacyMask"/>), and which servers, apps and places the PC's traffic went to is never in it.
/// </summary>
public static partial class LogReport
{
    public static string Product => AppRole.IsCompanion ? "Ready Network Watch Companion" : "Ready Network Watch";

    public static string FileName => $"{Product.Replace(" ", "")}-logs-{DateTime.Now:yyyy-MM-dd-HHmm}.txt";

    /// <summary>Tells the mask the names this copy knows: paired PCs, and the place set as this PC's location.</summary>
    public static void LearnNames(AppSettings? settings)
    {
        try
        {
            PrivacyMask.AddName(AppRole.MachineName, PrivacyMask.ThisPc);
            PrivacyMask.AddLocation(settings?.HomeLabel);
            if (File.Exists(DeviceData.FilePath))
                foreach (var d in RemoteConst.LoadJson<DeviceData>(DeviceData.FilePath).Devices)
                    foreach (var name in new[] { d.Name, d.MachineName, d.Host }) PrivacyMask.AddPc(name);
            if (File.Exists(CompanionData.FilePath))
                foreach (var m in RemoteConst.LoadJson<CompanionData>(CompanionData.FilePath).Mains) PrivacyMask.AddPc(m.Name);
        }
        catch { /* the names in those files stay unknown; everything else is still masked */ }
    }

    /// <summary>The whole file: the summary, the latest problems, and the log.</summary>
    public static string Build(IEnumerable<LogFact> facts, IEnumerable<string> logFiles)
    {
        var sb = new StringBuilder();
        void Heading(string text, char line = '-') => sb.AppendLine(text).AppendLine(new string(line, text.Length));

        Heading(Product + " logs", '=');
        var all = new List<LogFact>
        {
            new("Saved", $"{DateTime.Now:yyyy-MM-dd HH:mm}"),
            new("Program", $"{Product} {Web.WebServer.AppVersion}"),
            new("Windows", SystemInfo.Windows),
            new(".NET", Environment.Version.ToString()),
        };
        all.AddRange(facts);
        int width = all.Max(f => f.Name.Length) + 2;
        foreach (var f in all) sb.AppendLine($"{(f.Name + ":").PadRight(width)} {f.Value}");
        sb.AppendLine();

        var log = ReadAll(logFiles);
        var problems = log.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => ProblemRegex().IsMatch(l)).TakeLast(40).ToList();
        Heading(problems.Count == 0 ? "Recent problems: none in the log" : "Recent problems (newest last)");
        foreach (var line in problems) sb.AppendLine(line);
        sb.AppendLine();
        Heading("Log");
        sb.AppendLine(log.Length == 0 ? "(the log is empty)" : log);
        sb.AppendLine();
        sb.AppendLine("Personal details are masked: names, user and account names, the names of PCs and networks, email, IP and hardware");
        sb.AppendLine("addresses, home folders, locations, IDs and keys. The same name always gets the same tag, such as <pc-1a2b>.");
        sb.AppendLine("Which servers, apps and places this PC's traffic went to is not in this file.");
        return PrivacyMask.Mask(sb.ToString());
    }

    private static string ReadAll(IEnumerable<string> files)
    {
        var sb = new StringBuilder();
        foreach (var file in files)
        {
            if (!File.Exists(file)) continue;
            try
            {
                using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(f, Encoding.UTF8);
                sb.Append(r.ReadToEnd());
            }
            catch (Exception ex) { sb.AppendLine($"({Path.GetFileName(file)} could not be read: {ex.Message})"); }
        }
        return sb.ToString().TrimEnd();
    }

    [GeneratedRegex(@"^\S+ \S+ \[(?:WARN|ERROR)\]")]
    private static partial Regex ProblemRegex();
}
