using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using ReadyNetworkWatch.Capture;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Enrichment;

public sealed class ProcInfo
{
    public int Pid;
    public string Name = "";
    public string? Path;
    public string AppKey = "";
    public long CreateTime;
    public DateTime CheckedAt;
    public string? Services;
}

/// <summary>Maps process IDs to stable "app" identities, plus file metadata and icons.</summary>
public sealed class ProcessResolver
{
    private readonly ConcurrentDictionary<int, ProcInfo> _byPid = new();
    private readonly ConcurrentDictionary<string, byte[]?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<int, List<(string name, string display)>> _services = new();
    private DateTime _servicesAt = DateTime.MinValue;
    private readonly object _svcGate = new();

    /// <summary>Kernel process-start events (ETW mode) pre-seed names for short-lived processes.</summary>
    public void OnProcessStart(int pid, string imageName)
    {
        _byPid[pid] = BuildInfo(pid, imageName);
    }

    public void OnProcessStop(int pid)
    {
        // Keep the entry briefly: late network events for the PID can still arrive.
        if (_byPid.TryGetValue(pid, out var p)) p.CheckedAt = DateTime.MinValue.AddDays(1);
    }

    public ProcInfo Resolve(int pid)
    {
        if (_byPid.TryGetValue(pid, out var info) && (DateTime.UtcNow - info.CheckedAt).TotalSeconds < 60)
            return info;
        var fresh = BuildInfo(pid, null);
        // If the PID was recycled by a different program, the new identity wins; if the process is gone, keep the old one.
        if (fresh.Name.Length == 0)
        {
            if (info != null) { info.CheckedAt = DateTime.UtcNow; return info; }
            fresh.Name = $"PID {pid}"; fresh.AppKey = "Unknown process";
        }
        _byPid[pid] = fresh;
        return fresh;
    }

    private ProcInfo BuildInfo(int pid, string? hintName)
    {
        var p = new ProcInfo { Pid = pid, CheckedAt = DateTime.UtcNow };
        if (pid == 0 || pid == 4)
        {
            p.Name = "System"; p.AppKey = "System"; p.Path = null;
            return p;
        }
        var (path, ct) = NativeMethods.GetProcessImage(pid);
        p.Path = path; p.CreateTime = ct;
        string? name = path != null ? System.IO.Path.GetFileName(path) : null;
        if (name == null)
        {
            try { name = Process.GetProcessById(pid).ProcessName + ".exe"; } catch { }
        }
        name ??= hintName;
        if (name == null) return p;   // unknown: caller decides
        p.Name = name;
        p.AppKey = name;
        if (name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
        {
            var svcs = ServicesFor(pid);
            if (svcs.Count > 0)
            {
                var shortNames = svcs.Select(s => s.name).OrderBy(s => s).ToList();
                p.AppKey = $"svchost.exe ({string.Join(", ", shortNames.Take(2))}{(shortNames.Count > 2 ? $" +{shortNames.Count - 2}" : "")})";
                p.Services = string.Join(", ", svcs.Select(s => s.display));
            }
        }
        return p;
    }

    private List<(string name, string display)> ServicesFor(int pid)
    {
        lock (_svcGate)
        {
            if ((DateTime.UtcNow - _servicesAt).TotalSeconds > 60 || !_services.ContainsKey(pid))
            {
                if ((DateTime.UtcNow - _servicesAt).TotalSeconds > 5)
                {
                    try { _services = NativeMethods.GetServicesByPid(); } catch { }
                    _servicesAt = DateTime.UtcNow;
                }
            }
            return _services.TryGetValue(pid, out var l) ? l : new();
        }
    }

    public static (string? description, string? company) FileMeta(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return (null, null);
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            var desc = string.IsNullOrWhiteSpace(vi.FileDescription) ? vi.ProductName : vi.FileDescription;
            return (desc?.Trim(), vi.CompanyName?.Trim());
        }
        catch { return (null, null); }
    }

    public byte[]? GetIconPng(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        return _icons.GetOrAdd(path, p =>
        {
            try
            {
                if (!File.Exists(p)) return null;
                using var ico = Icon.ExtractAssociatedIcon(p);
                if (ico == null) return null;
                using var bmp = ico.ToBitmap();
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
            catch { return null; }
        });
    }
}
