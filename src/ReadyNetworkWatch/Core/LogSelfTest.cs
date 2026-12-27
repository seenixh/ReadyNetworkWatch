using System.Text;

namespace ReadyNetworkWatch.Core;

/// <summary>
/// Checks that personal details stay out of the log and the saved log file (made-up names and addresses, no network).
/// Run with --test-logs=&lt;report file&gt;; the exit code is the number of failed checks.
/// </summary>
internal static class LogSelfTest
{
    public static int Run(string reportFile)
    {
        var report = new StringBuilder();
        int failed = 0, passed = 0;
        void Check(string name, bool ok, string? detail = null)
        {
            if (ok) passed++; else failed++;
            report.AppendLine($"{(ok ? "ok  " : "FAIL")} {name}{(detail == null ? "" : " — " + PrivacyMask.Mask(detail))}");
        }
        // Gone: none of these are left. Kept: all of these are.
        void Masks(string name, string text, string[] gone, params string[] kept)
        {
            var m = PrivacyMask.Mask(text);
            Check(name, !gone.Any(g => m.Contains(g, StringComparison.OrdinalIgnoreCase)) && kept.All(k => m.Contains(k, StringComparison.Ordinal)), m);
            Check(name + ": masking twice changes nothing more", PrivacyMask.Mask(m) == m, PrivacyMask.Mask(m));
        }
        void Stays(string name, string text) => Check(name, PrivacyMask.Mask(text) == text, PrivacyMask.Mask(text));

        try
        {
            Masks("email", "Mail to ann.smith@example.com failed", ["ann.smith", "example.com"], "<email-", " failed");
            Masks("home folder", @"Cannot open C:\Users\Ann Smith\AppData\Local\ReadyNetworkWatch\geo\city.mmdb", ["Ann Smith"], @"C:\Users\<user>\AppData\Local\ReadyNetworkWatch\geo\city.mmdb");
            Masks("home folder in JSON", @"""path"": ""C:\\Users\\ann\\AppData\\Local\\x.json""", ["ann"], "<user>");
            Masks("other folders in a home folder", @"Could not find file 'C:\Users\ann\Documents\Tax letters\Dr Jones.docx'.", ["ann", "Tax", "Jones"], @"\…\*.docx'.");
            Masks("a file named in an error", @"Access to the path 'D:\Family\Jones\tool.exe' is denied.", ["Family", "Jones", "tool"], "'<file>.exe' is denied.");
            Masks("another app's folder in AppData", @"Could not load C:\Users\ann\AppData\Local\SomeChat\app-1.2\SomeChat.exe", ["ann", "SomeChat"], @"C:\Users\<user>\…\*.exe");
            Masks("a program named without quotes", @"Enrich app failed: System.IO.FileNotFoundException: C:\Program Files (x86)\Some Game\bin\game.exe at 3", ["Some Game", "game.exe"], "FileNotFoundException: <file>.exe at 3");
            Stays("the app's own files, without quotes", @"Cannot start C:\Program Files\Ready Network Watch\ReadyNetworkWatch.exe");
            Stays("the app's own files", @"Access to the path 'C:\Program Files\Ready Network Watch\wwwroot\index.html' is denied.");
            Stays("the Public folder", @"C:\Users\Public\Documents");

            Masks("IPv4", "Paired PC at 192.168.1.20:47820, was 10.0.0.5. Next: 172.16.4.4", ["192.168.1.20", "10.0.0.5", "172.16.4.4"], ":47820", "<ip-", ". Next");
            Masks("IPv6", "from fe80::1c2b:3a4d:5e6f:7a8b%12, [2001:db8:85a3::8a2e:370:7334]:47820 and ::ffff:203.0.113.9.", ["fe80", "2001:db8", "7334", "203.0.113.9"], ":47820");
            Stays("this PC itself", "Web UI on http://127.0.0.1:47800, any address 0.0.0.0, ::1");
            Stays("times and versions", "10:53:00 version 1.8.0.0, Version=10.0.0.0, Culture=neutral, build 10.0.100.1");
            Check("the same address gets the same tag", PrivacyMask.Mask("192.168.1.20") == PrivacyMask.Pc("192.168.1.20") && PrivacyMask.Mask("192.168.1.20") != PrivacyMask.Mask("192.168.1.21"));

            Masks("hardware address", "Adapter 1A-2B-3C-4D-5E-6F and 1a:2b:3c:4d:5e:6f", ["2B-3C", "2b:3c"], "<mac>");
            Masks("IDs, tokens and keys", "PC 00112233445566778899aabbccddeeff {12345678-ABCD-4321-ABCD-1234567890AB} S-1-5-21-1111111111-2222222222-3333333333-1001 --token=0123456789abcdef0123456789abcdef0123456789abcdef "
                + Convert.ToBase64String(new byte[32]), ["00112233", "ABCD", "1111111111", "01234567", "AAAA"], "<id>", "--token=");
            Masks("coordinates", "Home at 40.71, -74.01 set", ["40.71", "74.01"], "<location>", " set");

            Masks("a server in a connection error", "No such host is known. (private-site.example.org:443)", ["private-site", "example.org"], "<server-", ":443)");
            Masks("a web address", "GET https://private-site.example.org/list.txt?key=abc failed", ["private-site", "list.txt", "abc"], "https://<server-", " failed");
            Masks("a speed test server, named after a city", "Unable to connect to wss://ndt-mlab1-lga06.mlab-oti.measurement-lab.org/ndt/v7/download?access_token=abc or ndt-mlab1-lga06.mlab-oti.measurement-lab.org", ["lga06", "access_token"], "<server-");
            Stays("the app's own servers", "https://api.github.com/repos/seenixh/ReadyNetworkWatch/releases/latest (github.com:443)");
            Masks("a page address with the token", "at mount (http://127.0.0.1:47800/js/app.js?t=secret:12:3)", ["secret"], "http://127.0.0.1:47800/js/app.js");

            PrivacyMask.AddPc("ANNS-LAPTOP");
            PrivacyMask.AddPc("den.example.lan");
            PrivacyMask.AddNetwork("The Smith Family 5G");
            PrivacyMask.AddNetwork("Network 2");
            PrivacyMask.AddLocation("Springfield, United States");
            Masks("PC names", "anns-laptop and ANNS-LAPTOP (den.example.lan:47820) on den", ["anns", "example.lan", " den"], "<pc-", ":47820)");
            Check("a PC name gets the same tag whatever its case", PrivacyMask.Mask("anns-laptop") == PrivacyMask.Pc("ANNS-LAPTOP"));
            Stays("longer words with a PC's name in them", "XANNS-LAPTOPS");
            Check("a short or common PC name in the app's own lines", PrivacyMask.Pc("TV").StartsWith("<pc-") && PrivacyMask.Pc("Office").StartsWith("<pc-"));
            Masks("network name", "Connected to The Smith Family 5G", ["Smith"], "<network-");
            Stays("Windows' own network names", "Connected to Network 2");
            Masks("location", "Location set to Springfield, United States", ["Springfield"], "<location>");
            Masks("this PC and its user", $"{Environment.MachineName} as {Environment.UserName}", Environment.UserName.Length < 2 ? [Environment.MachineName] : [Environment.MachineName, Environment.UserName], " as ");

            // Lines from before 1.8.0, about PCs that were removed since.
            var older = Log.MaskOlder(string.Join("\r\n",
                "2026-12-01 10:00:00.000 [INFO] [engine] Paired with Office at study-pc",
                "2026-12-01 10:00:01.000 [INFO] [engine] Paired PC Emmas PC is online (emma.example)",
                "2026-12-01 10:00:02.000 [INFO] [engine] Paired PC Emmas PC isn't answering at emma.example: No answer",
                "2026-12-01 10:00:03.000 [INFO] [engine] Sending the location database (2026-12) to Emmas PC",
                "2026-12-01 10:00:04.000 [WARN] [engine] Sending the location database to Emmas PC failed: No answer",
                "2026-12-01 10:00:05.000 [INFO] [engine] Removed paired PC Emmas PC",
                "2026-12-01 10:00:06.000 [INFO] [engine] Companion: paired with Office (192.168.1.9)",
                "2026-12-01 10:00:07.000 [INFO] [engine] Companion: received the location database (city, 2026-12) from Office",
                "2026-12-01 10:00:08.000 [INFO] [engine] Companion: Office removed itself",
                "2026-12-01 10:00:09.000 [INFO] [engine] Companion: added the firewall rule for the local network"));
            Check("older lines: names of PCs, also removed ones", !new[] { "Office", "study", "Emma", "192.168" }.Any(x => older.Contains(x, StringComparison.OrdinalIgnoreCase)), older);
            Check("older lines: the rest stays", older.Split("\r\n").Length == 10 && older.Contains("No answer") && older.Contains("(2026-12) to <pc-") && older.EndsWith("Companion: added the firewall rule for the local network"));

            // The file: an older log with everything still in it, saved again.
            var temp = Path.Combine(Path.GetTempPath(), "rnw-log-selftest-" + Environment.ProcessId);
            Directory.CreateDirectory(temp);
            try
            {
                var old = Path.Combine(temp, "test.log.old");
                var log = Path.Combine(temp, "test.log");
                File.WriteAllText(old, "2026-12-01 10:00:00.000 [INFO] [engine] Paired PC ANNS-LAPTOP is online (192.168.1.20)\r\n");
                File.WriteAllText(log, "2026-12-02 10:00:00.000 [ERROR] [engine] Enrich host failed: System.Net.Sockets.SocketException (11001): No such host is known. (private-site.example.org:443)\r\n"
                    + "   at ReadyNetworkWatch.Core.TrafficEngine.Enrich() in C:\\Users\\ann\\Documents\\src\\TrafficEngine.cs:line 5\r\n"
                    + "2026-12-02 10:00:01.000 [WARN] [ui] Pairing with 192.168.1.20 failed: ann.smith@example.com\r\n");
                using var writing = new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);   // the engine has it open
                var text = LogReport.Build([new("Capture", "etw"), new("  " + PrivacyMask.Pc("ANNS-LAPTOP"), "online at 192.168.1.20")], [old, log, Path.Combine(temp, "missing.log")]);
                Check("saved file: version and Windows", text.Contains("Windows") && text.Contains(Web.WebServer.AppVersion) && text.Contains("Capture:"));
                Check("saved file: older lines first, then the newer ones", text.LastIndexOf("is online", StringComparison.Ordinal) is > 0 and var a && text.LastIndexOf("Pairing with", StringComparison.Ordinal) > a);
                Check("saved file: errors and warnings listed first", text.IndexOf("Enrich host failed", StringComparison.Ordinal) < text.IndexOf("is online (", StringComparison.Ordinal) && text.Contains("newest last"));
                Check("saved file: error details kept", text.Contains("SocketException (11001)") && text.Contains("TrafficEngine.Enrich()") && text.Contains(":line 5"));
                foreach (var secret in new[] { "ANNS", "192.168.1.20", "private-site", "ann.smith", @"Users\ann" })
                    Check($"saved file: {secret.Length} letters of a personal detail are gone", !text.Contains(secret, StringComparison.OrdinalIgnoreCase));
                Check("saved file: name", LogReport.FileName.StartsWith("ReadyNetworkWatch") && LogReport.FileName.EndsWith(".txt"), LogReport.FileName);
            }
            finally { try { Directory.Delete(temp, true); } catch { } }
        }
        catch (Exception ex)
        {
            failed++;
            report.AppendLine("FAIL the self-test stopped: " + ex);
        }
        report.AppendLine(failed == 0 ? $"ALL PASSED ({passed} checks)" : $"{failed} of {passed + failed} checks failed");
        File.WriteAllText(reportFile, report.ToString());
        return failed;
    }
}
