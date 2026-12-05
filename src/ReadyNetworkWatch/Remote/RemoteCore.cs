using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Remote;

/// <summary>
/// Which way this copy of Ready Network Watch runs. A companion records its own PC's traffic and lets the PCs paired
/// with it (the "main" app) view it over the local network; it has no dashboard or widget of its own. The installer
/// chooses by writing companion.mode next to the program; <c>--companion</c> does the same for testing.
/// </summary>
public static class AppRole
{
    public const string MarkerFile = "companion.mode";

    public static bool IsCompanion { get; } =
        Environment.GetCommandLineArgs().Contains("--companion", StringComparer.OrdinalIgnoreCase)
        || File.Exists(Path.Combine(AppContext.BaseDirectory, MarkerFile));

    /// <summary>This PC's name as other PCs and the sidebar show it. --pc-name=&lt;name&gt; (testing and screenshots only)
    /// stands in for the real computer name.</summary>
    public static string MachineName { get; } = Environment.GetCommandLineArgs()
        .FirstOrDefault(a => a.StartsWith("--pc-name=", StringComparison.OrdinalIgnoreCase)) is { Length: > 10 } n
        ? n[10..].Trim('"') : Environment.MachineName;
}

public static class RemoteConst
{
    /// <summary>The companion's HTTPS port on the local network.</summary>
    public const int Port = 47820;
    /// <summary>UDP port companions answer "who's there?" broadcasts on, so the main app can list them.</summary>
    public const int DiscoveryPort = 47821;
    public const string DiscoverProbe = "RNW-DISCOVER/1";
    /// <summary>Not "Ready Network Watch - …": that prefix marks the blocks users make, which the uninstaller asks about.</summary>
    public const string FirewallRule = "Ready Network Watch Companion";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static string KeyHash(string key) => Sha256Hex(System.Text.Encoding.UTF8.GetBytes(key));

    /// <summary>Private, link-local and loopback addresses: the only ones a companion talks to.</summary>
    public static bool IsLocalNetwork(System.Net.IPAddress ip)
    {
        ip = NetUtil.Normalize(ip);
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);   // last: CGNAT, used by some mesh VPNs
        }
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal) return true;
        return false;
    }

    /// <summary>Writes a JSON file through a temporary copy, so a crash never leaves half a file.</summary>
    public static void SaveJson<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, true);
    }

    public static T LoadJson<T>(string path) where T : new()
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? new T() : new T(); }
        catch (Exception ex) { Log.Error($"Could not read {Path.GetFileName(path)}; starting fresh", ex); return new T(); }
    }
}

// ---------------------------------------------------------------------- companion side

/// <summary>A main app this companion has paired with. Only a hash of its key is kept.</summary>
public sealed class PairedMain
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string KeyHash { get; set; } = "";
    public long PairedAt { get; set; }
    public long LastSeen { get; set; }
    public string? LastAddress { get; set; }
}

/// <summary>companion.json: who may view this PC, and whether they may change anything.</summary>
public sealed class CompanionData
{
    public string Id { get; set; } = "";
    /// <summary>Off by default: paired PCs can look but not block, exclude, pause or change settings.</summary>
    public bool AllowChanges { get; set; }
    public List<PairedMain> Mains { get; set; } = new();

    public static string FilePath => Path.Combine(AppPaths.DataDir, "companion.json");
}

// ---------------------------------------------------------------------- main side

/// <summary>A companion PC the main app can view. The key and the pinned certificate hash are secrets kept here only.</summary>
public sealed class PairedDevice
{
    public string Id { get; set; } = "";
    /// <summary>What the user calls it (starts as the PC's own name).</summary>
    public string Name { get; set; } = "";
    public string MachineName { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = RemoteConst.Port;
    public string CertHash { get; set; } = "";
    public string Key { get; set; } = "";
    public long PairedAt { get; set; }
    public long LastSeen { get; set; }
    /// <summary>Newest alert already passed on as a notification (so a restart doesn't repeat them).</summary>
    public long LastAlertId { get; set; } = -1;
}

/// <summary>devices.json (kept apart from settings.json so the keys never reach the dashboard).</summary>
public sealed class DeviceData
{
    public string SelfId { get; set; } = "";
    public List<PairedDevice> Devices { get; set; } = new();

    public static string FilePath => Path.Combine(AppPaths.DataDir, "devices.json");
}

/// <summary>The companion's TLS identity: a self-signed certificate the main app pins when it pairs.</summary>
public static class CompanionCert
{
    public static string FilePath => Path.Combine(AppPaths.DataDir, "companion-cert.pfx");

    public static X509Certificate2 LoadOrCreate()
    {
        if (File.Exists(FilePath))
        {
            try { return X509CertificateLoader.LoadPkcs12FromFile(FilePath, null, X509KeyStorageFlags.UserKeySet); }
            catch (Exception ex) { Log.Error("The companion certificate is unreadable; making a new one (paired PCs must pair again)", ex); }
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=Ready Network Watch Companion {Environment.MachineName}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var made = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(25));
        // Windows' TLS stack can't use an in-memory key: save it and load it back as a stored key.
        var pfx = made.Export(X509ContentType.Pfx);
        File.WriteAllBytes(FilePath, pfx);
        Log.Info("Made the companion's certificate");
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
    }
}
