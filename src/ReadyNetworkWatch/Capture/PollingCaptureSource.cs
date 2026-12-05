using System.Net.NetworkInformation;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Capture;

/// <summary>
/// Reads the OS TCP connection table. On its own (no admin rights) it provides connections, owning apps,
/// states and durations plus total adapter throughput. Alongside ETW it reconciles which TCP connections
/// are still open (ETW only reports connections that open or carry traffic after it starts).
/// </summary>
public sealed class PollingCaptureSource : IDisposable
{
    private readonly TrafficEngine _engine;
    private readonly bool _primary;
    private readonly System.Threading.Timer _timer;
    private long _lastSent = -1, _lastRecv = -1;
    private int _busy;

    public PollingCaptureSource(TrafficEngine engine, bool primary)
    {
        _engine = engine;
        _primary = primary;
        _timer = new System.Threading.Timer(_ => Poll(), null, 200, primary ? 1000 : 3000);
    }

    private void Poll()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            _engine.SyncTcpTable(NativeMethods.GetTcpTable(), touchLastSeen: _primary);
            if (_primary) SampleAdapters();
        }
        catch (Exception ex) { Log.Error("TCP table poll failed", ex); }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private void SampleAdapters()
    {
        long sent = 0, recv = 0;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try
            {
                var st = ni.GetIPStatistics();
                sent += st.BytesSent; recv += st.BytesReceived;
            }
            catch { }
        }
        if (_lastSent >= 0)
            _engine.SetInterfaceRates(Math.Max(0, sent - _lastSent), Math.Max(0, recv - _lastRecv));
        _lastSent = sent; _lastRecv = recv;
    }

    public void Dispose() => _timer.Dispose();
}
