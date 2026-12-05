using System.Net;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Capture;

/// <summary>
/// Full-fidelity capture using Event Tracing for Windows (needs administrator rights):
///  * kernel TCP/IP + UDP/IP events → per-connection bytes sent/received with the owning process ID
///  * kernel process events → names of short-lived processes
///  * Microsoft-Windows-DNS-Client → the hostname each IP was looked up as
/// No driver is installed and no packet contents are read.
/// </summary>
public sealed class EtwCaptureSource : IDisposable
{
    private readonly TrafficEngine _engine;
    private TraceEventSession? _kernel, _dns;
    private enum Op { Send, Recv, Connect, Accept, Disconnect, Retransmit }

    public EtwCaptureSource(TrafficEngine engine) => _engine = engine;

    public static bool IsElevated() => TraceEventSession.IsElevated() == true;

    public void Start()
    {
        // Capture sessions from before the rename (Traffic Atlas) can outlive a crash; end them so they don't linger.
        foreach (var legacy in new[] { "TrafficAtlas-Kernel", "TrafficAtlas-DNS" })
            try { TraceEventSession.GetActiveSession(legacy)?.Stop(true); } catch { }
        _kernel = CreateKernelSession();
        var k = _kernel.Source.Kernel;
        k.TcpIpSend += e => Net(e, false, Proto.Tcp, Op.Send);
        k.TcpIpRecv += e => Net(e, false, Proto.Tcp, Op.Recv);
        k.TcpIpConnect += e => Net(e, false, Proto.Tcp, Op.Connect);
        k.TcpIpAccept += e => Net(e, false, Proto.Tcp, Op.Accept);
        k.TcpIpDisconnect += e => Net(e, false, Proto.Tcp, Op.Disconnect);
        k.TcpIpRetransmit += e => Net(e, false, Proto.Tcp, Op.Retransmit);
        k.TcpIpSendIPV6 += e => Net(e, true, Proto.Tcp, Op.Send);
        k.TcpIpRecvIPV6 += e => Net(e, true, Proto.Tcp, Op.Recv);
        k.TcpIpConnectIPV6 += e => Net(e, true, Proto.Tcp, Op.Connect);
        k.TcpIpAcceptIPV6 += e => Net(e, true, Proto.Tcp, Op.Accept);
        k.TcpIpDisconnectIPV6 += e => Net(e, true, Proto.Tcp, Op.Disconnect);
        k.TcpIpRetransmitIPV6 += e => Net(e, true, Proto.Tcp, Op.Retransmit);
        k.UdpIpSend += e => Net(e, false, Proto.Udp, Op.Send);
        k.UdpIpRecv += e => Net(e, false, Proto.Udp, Op.Recv);
        k.UdpIpSendIPV6 += e => Net(e, true, Proto.Udp, Op.Send);
        k.UdpIpRecvIPV6 += e => Net(e, true, Proto.Udp, Op.Recv);
        k.ProcessStartGroup += e =>
        {
            if (!string.IsNullOrEmpty(e.ImageFileName)) _engine.Procs.OnProcessStart(e.ProcessID, e.ImageFileName);
        };
        k.ProcessStop += e => _engine.Procs.OnProcessStop(e.ProcessID);
        var kernelSession = _kernel;
        new Thread(() =>
        {
            try { kernelSession.Source.Process(); }
            catch (Exception ex) { Log.Error("Kernel ETW processing stopped", ex); }
        }) { IsBackground = true, Name = "ETW-Kernel" }.Start();

        try
        {
            _dns = new TraceEventSession("ReadyNetworkWatch-DNS");
            _dns.EnableProvider("Microsoft-Windows-DNS-Client", TraceEventLevel.Verbose);
            var reg = new RegisteredTraceEventParser(_dns.Source);
            reg.All += OnDnsEvent;
            var dnsSession = _dns;
            new Thread(() =>
            {
                try { dnsSession.Source.Process(); }
                catch (Exception ex) { Log.Error("DNS ETW processing stopped", ex); }
            }) { IsBackground = true, Name = "ETW-DNS" }.Start();
        }
        catch (Exception ex) { Log.Warn("DNS client tracing unavailable: " + ex.Message); }

        // Names for connections that were opened before we started.
        ThreadPool.QueueUserWorkItem(_ => Log.Info($"Seeded {_engine.Names.LoadDnsCache()} names from the DNS cache"));
    }

    private static TraceEventSession CreateKernelSession()
    {
        const KernelTraceEventParser.Keywords kw = KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process;
        try
        {
            // Windows 8+ allows a private "system logger" session, so we don't fight other tools for "NT Kernel Logger".
            var s = new TraceEventSession("ReadyNetworkWatch-Kernel");
            s.EnableKernelProvider(kw);
            return s;
        }
        catch (Exception ex)
        {
            Log.Warn("Private kernel session failed, falling back to NT Kernel Logger: " + ex.Message);
            var s = new TraceEventSession(KernelTraceEventParser.KernelSessionName);
            s.EnableKernelProvider(kw);
            return s;
        }
    }

    // Kernel TCP/UDP payload layout (Vista+, TcpIp_TypeGroup*/UdpIp_TypeGroup*):
    //   uint32 PID, uint32 size, daddr, saddr, uint16 dport, uint16 sport (ports in network byte order)
    //   IPv4 addresses are 4 bytes, IPv6 are 16 bytes.
    private void Net(TraceEvent e, bool v6, Proto proto, Op op)
    {
        try
        {
            if (e.Version < 1) return;
            var d = e.EventData();
            int alen = v6 ? 16 : 4;
            int need = 8 + alen * 2 + 4;
            if (d.Length < need) return;
            int pid = BitConverter.ToInt32(d, 0);
            int size = BitConverter.ToInt32(d, 4);
            var daddr = NetUtil.Normalize(new IPAddress(new ReadOnlySpan<byte>(d, 8, alen)));
            var saddr = NetUtil.Normalize(new IPAddress(new ReadOnlySpan<byte>(d, 8 + alen, alen)));
            int po = 8 + alen * 2;
            int dport = (d[po] << 8) | d[po + 1];
            int sport = (d[po + 2] << 8) | d[po + 3];
            if (pid < 0) return;

            // saddr/sport is normally the local end for both directions; verify against our own addresses.
            IPAddress local = saddr, remote = daddr; int lport = sport, rport = dport;
            if (!NetUtil.IsLocalAddress(saddr) && NetUtil.IsLocalAddress(daddr))
            {
                local = daddr; remote = saddr; lport = dport; rport = sport;
            }

            switch (op)
            {
                case Op.Send: _engine.OnTraffic(pid, proto, local, lport, remote, rport, size, true); break;
                case Op.Recv: _engine.OnTraffic(pid, proto, local, lport, remote, rport, size, false); break;
                case Op.Connect: _engine.OnConnect(pid, local, lport, remote, rport, false); break;
                case Op.Accept: _engine.OnConnect(pid, local, lport, remote, rport, true); break;
                case Op.Disconnect: _engine.OnDisconnect(pid, local, lport, remote, rport); break;
                case Op.Retransmit: _engine.OnRetransmit(pid, local, lport, remote, rport); break;
            }
        }
        catch (Exception ex) { Log.Error("ETW event parse failed", ex); }
    }

    private void OnDnsEvent(TraceEvent e)
    {
        try
        {
            if ((int)e.ID != 3008) return;    // "DNS query is completed"
            var name = e.PayloadByName("QueryName") as string;
            var results = e.PayloadByName("QueryResults") as string;
            if (!string.IsNullOrEmpty(name)) _engine.Names.LearnFromDnsEvent(name, results);
        }
        catch { }
    }

    public void Dispose()
    {
        try { _kernel?.Dispose(); } catch { }
        try { _dns?.Dispose(); } catch { }
    }
}
