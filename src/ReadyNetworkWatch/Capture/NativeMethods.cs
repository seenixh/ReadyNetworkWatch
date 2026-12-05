using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using ReadyNetworkWatch.Core;

namespace ReadyNetworkWatch.Capture;

public static class NativeMethods
{
    // ---------- IP Helper: connection tables (no admin rights needed) ----------
    private const int AF_INET = 2, AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved = 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state, localAddr, localPort, remoteAddr, remotePort, owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] localAddr;
        public uint localScopeId, localPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] remoteAddr;
        public uint remoteScopeId, remotePort, state, owningPid;
    }

    public readonly record struct TcpRow(int Pid, IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort, int State);

    public static string TcpStateName(int s) => s switch
    {
        1 => "Closed", 2 => "Listening", 3 => "SYN sent", 4 => "SYN received", 5 => "Established",
        6 => "FIN wait 1", 7 => "FIN wait 2", 8 => "Close wait", 9 => "Closing", 10 => "Last ACK",
        11 => "Time wait", 12 => "Delete TCB", _ => "Unknown",
    };

    private static int Port(uint p) => (int)(((p & 0xFF) << 8) | ((p >> 8) & 0xFF));

    public static List<TcpRow> GetTcpTable()
    {
        var rows = new List<TcpRow>(256);
        foreach (var af in new[] { AF_INET, AF_INET6 })
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, TCP_TABLE_OWNER_PID_ALL);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                size += 4096;
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (GetExtendedTcpTable(buf, ref size, false, af, TCP_TABLE_OWNER_PID_ALL) != 0) continue;
                    int count = Marshal.ReadInt32(buf);
                    var p = buf + 4;
                    if (af == AF_INET)
                    {
                        int sz = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                        for (int i = 0; i < count; i++, p += sz)
                        {
                            var r = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(p);
                            rows.Add(new TcpRow((int)r.owningPid, new IPAddress(r.localAddr), Port(r.localPort),
                                new IPAddress(r.remoteAddr), Port(r.remotePort), (int)r.state));
                        }
                    }
                    else
                    {
                        int sz = Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();
                        for (int i = 0; i < count; i++, p += sz)
                        {
                            var r = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(p);
                            rows.Add(new TcpRow((int)r.owningPid, NetUtil.Normalize(new IPAddress(r.localAddr)), Port(r.localPort),
                                NetUtil.Normalize(new IPAddress(r.remoteAddr)), Port(r.remotePort), (int)r.state));
                        }
                    }
                    break;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        return rows;
    }

    // ---------- Process image path ----------
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);

    public static (string? path, long createTime) GetProcessImage(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return (null, 0);
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            string? path = QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            long ct = GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0;
            return (path, ct);
        }
        finally { CloseHandle(h); }
    }

    // ---------- Services hosted per process (for svchost.exe) ----------
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? db, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr h);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusEx(IntPtr hSc, int infoLevel, uint serviceType, uint serviceState,
        IntPtr services, int bufSize, out int bytesNeeded, out int servicesReturned, ref int resumeHandle, string? group);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public IntPtr lpServiceName, lpDisplayName;
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode,
            dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags;
    }

    public static Dictionary<int, List<(string name, string display)>> GetServicesByPid()
    {
        var map = new Dictionary<int, List<(string, string)>>();
        var scm = OpenSCManager(null, null, 0x0004 /* SC_MANAGER_ENUMERATE_SERVICE */);
        if (scm == IntPtr.Zero) return map;
        try
        {
            int resume = 0;
            EnumServicesStatusEx(scm, 0, 0x30 /* WIN32 */, 1 /* ACTIVE */, IntPtr.Zero, 0, out int needed, out _, ref resume, null);
            if (needed <= 0) return map;
            var buf = Marshal.AllocHGlobal(needed + 1024);
            try
            {
                resume = 0;
                if (!EnumServicesStatusEx(scm, 0, 0x30, 1, buf, needed + 1024, out _, out int count, ref resume, null)) return map;
                int sz = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                for (int i = 0; i < count; i++)
                {
                    var s = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(buf + i * sz);
                    if (s.dwProcessId == 0) continue;
                    var name = Marshal.PtrToStringUni(s.lpServiceName) ?? "";
                    var disp = Marshal.PtrToStringUni(s.lpDisplayName) ?? name;
                    if (!map.TryGetValue((int)s.dwProcessId, out var list)) map[(int)s.dwProcessId] = list = new();
                    list.Add((name, disp));
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseServiceHandle(scm); }
        return map;
    }
}
