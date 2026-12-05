using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Enrichment;

/// <summary>
/// Verifies Authenticode signatures (embedded and catalog-signed Windows files) in batches using
/// PowerShell's Get-AuthenticodeSignature, which handles catalog lookups correctly.
/// </summary>
public sealed class SignatureChecker
{
    public sealed record Result(string Status, string? Publisher);

    private readonly ConcurrentDictionary<string, Result> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _signal = new(0);

    public event Action<string, Result>? Checked;

    public SignatureChecker()
    {
        var t = new Thread(Worker) { IsBackground = true, Name = "SignatureChecker", Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    public Result? TryGet(string path) => _cache.TryGetValue(path, out var r) ? r : null;

    public void Enqueue(string? path)
    {
        if (string.IsNullOrEmpty(path) || _cache.ContainsKey(path) || !_queued.TryAdd(path, 0)) return;
        _pending.Enqueue(path);
        _signal.Release();
    }

    private void Worker()
    {
        while (true)
        {
            _signal.Wait();
            Thread.Sleep(1500); // let a burst of new apps accumulate into one batch
            var batch = new List<string>();
            while (_pending.TryDequeue(out var p)) batch.Add(p);
            while (_signal.CurrentCount > 0) _signal.Wait(0);
            if (batch.Count == 0) continue;
            foreach (var chunk in batch.Chunk(25))
            {
                try { RunBatch(chunk.ToList()); }
                catch (Exception ex) { Log.Error("Signature check failed", ex); }
            }
        }
    }

    private void RunBatch(List<string> paths)
    {
        var list = string.Join(",", paths.Select(p => "'" + p.Replace("'", "''") + "'"));
        var script =
            "$ErrorActionPreference='SilentlyContinue';[Console]::OutputEncoding=[Text.Encoding]::UTF8;" +
            "$paths = @(" + list + ");" +
            "$out = foreach ($p in $paths) { $s = Get-AuthenticodeSignature -LiteralPath $p; " +
            "[pscustomobject]@{ p = $p; s = [string]$s.Status; c = if ($s.SignerCertificate) { $s.SignerCertificate.Subject } else { '' } } };" +
            "ConvertTo-Json -InputObject @($out) -Compress";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + encoded)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var proc = Process.Start(psi)!;
        var json = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(60_000);

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var path = el.GetProperty("p").GetString() ?? "";
            var status = el.GetProperty("s").GetString() ?? "";
            var subject = el.GetProperty("c").GetString() ?? "";
            var result = new Result(status switch
            {
                "Valid" => "valid",
                "NotSigned" => "unsigned",
                "HashMismatch" or "NotTrusted" or "Incompatible" => "invalid",
                _ => "unknown",
            }, ParseCn(subject));
            _cache[path] = result;
            Checked?.Invoke(path, result);
        }
    }

    private static string? ParseCn(string subject)
    {
        if (string.IsNullOrEmpty(subject)) return null;
        foreach (var part in SplitDn(subject))
            if (part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) return part[3..].Trim('"', ' ');
        foreach (var part in SplitDn(subject))
            if (part.StartsWith("O=", StringComparison.OrdinalIgnoreCase)) return part[2..].Trim('"', ' ');
        return subject;
    }

    private static IEnumerable<string> SplitDn(string dn)
    {
        var sb = new StringBuilder();
        bool q = false;
        foreach (var ch in dn)
        {
            if (ch == '"') q = !q;
            if (ch == ',' && !q) { yield return sb.ToString().Trim(); sb.Clear(); continue; }
            sb.Append(ch);
        }
        if (sb.Length > 0) yield return sb.ToString().Trim();
    }
}
