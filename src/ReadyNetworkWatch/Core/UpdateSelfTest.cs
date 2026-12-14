using System.Diagnostics;
using System.Text;

namespace ReadyNetworkWatch.Core;

/// <summary>
/// Checks of the update logic that need no network or installer: release notes as text, versions, checksums, a
/// release's parsing, Setup's stop reason, the installer file check and what updates.json remembers. Run with
/// --test-updates=&lt;report file&gt;; the exit code is the number of failed checks.
/// </summary>
internal static class UpdateSelfTest
{
    public static int Run(string reportFile)
    {
        var report = new StringBuilder();
        int failed = 0, passed = 0;
        void Check(string name, bool ok, string? detail = null)
        {
            if (ok) passed++; else failed++;
            report.AppendLine($"{(ok ? "ok  " : "FAIL")} {name}{(ok || detail == null ? "" : " — " + detail)}");
        }
        void Throws(string name, Action a, string expect)
        {
            try { a(); Check(name, false, "no error"); }
            catch (InvalidOperationException ex) { Check(name, ex.Message.Contains(expect, StringComparison.Ordinal), ex.Message); }
            catch (Exception ex) { Check(name, false, ex.GetType().Name + ": " + ex.Message); }
        }

        var temp = Path.Combine(Path.GetTempPath(), "rnw-update-selftest-" + Environment.ProcessId);
        Directory.CreateDirectory(temp);
        try
        {
            // Notes
            var notes = GitHubUpdates.NotesToPlainText("> [!WARNING]\n> **Use it at your own risk.**\n\n## What's new\n\n- **A new card** with [a link](https://example.com).\n* `code` too\n\n| A | B |\n|---|---|\n| one | two |\n\n\n\nEnd");
            Check("notes: quote mark and alert tag dropped", notes.StartsWith("Use it at your own risk."), notes);
            Check("notes: heading mark dropped", notes.Contains("\nWhat's new\n"), notes);
            Check("notes: list items as bullets, link text kept", notes.Contains("• A new card with a link.") && notes.Contains("• code too"), notes);
            Check("notes: table row as a bullet, header dropped", notes.Contains("• one — two") && !notes.Contains("A — B"), notes);
            Check("notes: no runs of blank lines", !notes.Contains("\n\n\n"), notes);
            Check("notes: none", GitHubUpdates.NotesToPlainText(null) == "" && GitHubUpdates.NotesToPlainText("  ") == "");

            // Versions and checksums
            Check("version: v1.7 is 1.7.0", GitHubUpdates.ParseVersion("v1.7") == new Version(1, 7, 0, 0));
            Check("version: 1.10.0 is newer than 1.9.9", GitHubUpdates.IsNewer(new Version(1, 10, 0), "1.9.9"));
            Check("version: 1.7.0 isn't newer than 1.7.0+abc", !GitHubUpdates.IsNewer(new Version(1, 7, 0), "1.7.0+abc"));
            Check("version: shown as 1.7.0", GitHubUpdates.Format(new Version(1, 7, 0, 0)) == "1.7.0");
            var hash = new string('a', 63) + "B";
            Check("checksum file read", GitHubUpdates.ParseSha256($"{hash}  ReadyNetworkWatch-Setup-1.7.0.exe\n") == hash.ToLowerInvariant());
            Check("checksum file without a hash", GitHubUpdates.ParseSha256("nothing here") == null);

            // A release
            var json = """
                {"tag_name":"v1.7.1","name":"Ready Network Watch 1.7.1","html_url":"https://github.com/seenixh/ReadyNetworkWatch/releases/tag/v1.7.1",
                 "published_at":"2026-12-14T10:00:00Z","body":"## What's new\n- **Better**",
                 "assets":[{"name":"ReadyNetworkWatch-Setup-1.7.1.exe","browser_download_url":"https://github.com/seenixh/ReadyNetworkWatch/releases/download/v1.7.1/ReadyNetworkWatch-Setup-1.7.1.exe","size":123,"digest":"sha256:HASH"},
                           {"name":"ReadyNetworkWatch-Setup-1.7.1.exe.sha256","browser_download_url":"https://github.com/seenixh/ReadyNetworkWatch/releases/download/v1.7.1/ReadyNetworkWatch-Setup-1.7.1.exe.sha256","size":98},
                           {"name":"elsewhere.exe","browser_download_url":"http://127.0.0.1:8770/elsewhere.exe","size":1}]}
                """.Replace("HASH", hash);
            var release = GitHubUpdates.Parse(json);
            Check("release: version and notes", release?.VersionText == "1.7.1" && release.Notes == "What's new\n• Better", release?.Notes);
            Check("release: installer, its checksum and GitHub's digest", release?.Installer(ProjectLinks.InstallerPrefix) is { Size: 123 } i
                && i.Sha256 == hash.ToLowerInvariant() && release.ChecksumFor(i) != null);
            Check("release: an asset somewhere else is left out (no test feed)", ProjectLinks.TestFeed != null || release?.Assets.Count == 2);
            Check("addresses: GitHub's allowed", GitHubUpdates.IsAllowedUrl("https://objects.githubusercontent.com/x"));
            Check("addresses: plain http refused", !GitHubUpdates.IsAllowedUrl("http://github.com/x"));

            // Setup's arguments and its log
            var args = GitHubUpdates.SetupArguments(@"C:\t\ReadyNetworkWatch-Setup-1.7.1.exe");
            Check("Setup arguments: click update with its log, no /RELAUNCH", args.Contains("/SILENT") && args.Contains("/UPDATE=click")
                && args.Contains(@"/LOG=""C:\t\ReadyNetworkWatch-Setup-1.7.1.log""") && !args.Contains("RELAUNCH") && args.Contains("/TYPE="), args);
            Check("close event name", UpdateService.CloseEventName(42) == @"Local\ReadyNetworkWatch.UpdateClose.42");
            string[] log =
            [
                "2026-12-14 10:00:00.100   Log opened. (Time zone: UTC-05:00)",
                "2026-12-14 10:00:01.200   PrepareToInstall failed: This test installer stops here (/DTestFail).",
                "",
                "2026-12-14 10:00:01.300   Need to restart Windows? No",
            ];
            Check("Setup's stop reason", GitHubUpdates.SetupStopReason(log) == "This test installer stops here (/DTestFail).", GitHubUpdates.SetupStopReason(log));
            Check("Setup's log without a stop reason", GitHubUpdates.SetupStopReason(["2026-12-14 10:00:00.100   Log opened."]) == null);
            var logFile = Path.Combine(temp, "setup.log");
            File.WriteAllLines(logFile, log);
            Check("Setup's exit code 7 with the reason", GitHubUpdates.DescribeSetupExit(7, logFile).EndsWith("(/DTestFail)."), GitHubUpdates.DescribeSetupExit(7, logFile));
            Check("Setup's exit code 5", GitHubUpdates.DescribeSetupExit(5) == "Setup was canceled.");

            // The installer file check (this program's own file stands in for an installer)
            var exe = Environment.ProcessPath!;
            var own = FileVersionInfo.GetVersionInfo(exe);
            Throws("installer check: another product is refused", () => GitHubUpdates.CheckInstallerFile(exe, "Some Other App", "0.1"), "isn't the Some Other App installer");
            Throws("installer check: not newer is refused", () => GitHubUpdates.CheckInstallerFile(exe, ProjectLinks.InstallerProduct, own.FileVersion ?? "1.0"), "isn't newer");
            try { GitHubUpdates.CheckInstallerFile(exe, ProjectLinks.InstallerProduct, "0.1"); Check("installer check: newer and the right product is accepted", true); }
            catch (Exception ex) { Check("installer check: newer and the right product is accepted", false, ex.Message); }

            // updates.json
            var file = Path.Combine(temp, UpdateState.FileName);
            new UpdateState { SkipVersion = "1.7.1", Announced = "1.7.1", LastCheckUtc = new DateTime(2026, 12, 14, 1, 2, 3, DateTimeKind.Utc) }.Save(file);
            var loaded = UpdateState.Load(file);
            Check("updates.json: saved and read back", loaded.SkipVersion == "1.7.1" && loaded.Announced == "1.7.1" && loaded.LastCheckUtc?.Hour == 1);
            Check("updates.json: skipped version", release != null && loaded.IsSkipped(release));
            File.WriteAllText(file, "{ not json");
            Check("updates.json: damaged reads as new", UpdateState.Load(file).SkipVersion == null);
            Check("updates.json: missing reads as new", UpdateState.Load(Path.Combine(temp, "none.json")).Installing == null);

            UpdateOutcome After(string current, string? installing, bool bySetup, bool running, out string? version, out string? reason, out UpdateState st)
            {
                st = new UpdateState { Installing = installing, InstallerPid = 4242, InstallerLog = logFile };
                return st.AfterStart(current, bySetup, _ => running, out version, out reason);
            }
            Check("after start: installed", After("1.7.1", "1.7.1", true, false, out var v, out var why, out var s1) == UpdateOutcome.Installed
                && v == "1.7.1" && why == null && s1.Installing == null);
            Check("after start: newer than wanted counts as installed", After("1.7.2", "1.7.1", false, false, out _, out _, out _) == UpdateOutcome.Installed);
            Check("after start: not installed, with Setup's reason", After("1.7.0", "1.7.1", true, true, out _, out why, out var s2) == UpdateOutcome.NotInstalled
                && why == "This test installer stops here (/DTestFail)." && s2.Installing == null, why);
            Check("after start: Setup still running waits", After("1.7.0", "1.7.1", false, true, out _, out _, out var s3) == UpdateOutcome.None && s3.Installing == "1.7.1");
            Check("after start: Setup gone, not installed", After("1.7.0", "1.7.1", false, false, out _, out _, out _) == UpdateOutcome.NotInstalled);
            Check("after start: nothing was being installed", After("1.7.0", null, true, false, out _, out _, out _) == UpdateOutcome.None);
            Check("Setup running: not some other process", !UpdateState.IsSetupRunning(Environment.ProcessId));
        }
        catch (Exception ex)
        {
            failed++;
            report.AppendLine("FAIL the self-test stopped: " + ex);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
        report.AppendLine(failed == 0 ? $"ALL PASSED ({passed} checks)" : $"{failed} of {passed + failed} checks failed");
        File.WriteAllText(reportFile, report.ToString());
        return failed;
    }
}
