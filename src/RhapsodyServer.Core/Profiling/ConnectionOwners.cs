using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace RhapsodyServer.Core.Profiling;

/// <summary>Finds which process owns the client end of a local TCP connection.</summary>
public interface IConnectionOwners
{
    /// <param name="clientPort">The client's (ephemeral) port.</param>
    /// <param name="serverPort">The port the client connected to.</param>
    (int? Pid, string? Name) Lookup(int clientPort, int serverPort);
}

public sealed class NullConnectionOwners : IConnectionOwners
{
    public static readonly NullConnectionOwners Instance = new();
    public (int? Pid, string? Name) Lookup(int clientPort, int serverPort) => (null, null);
}

/// <summary>
/// Windows: asks the TCP table which PID owns the connection. A php-cgi worker handles one request at a time,
/// so a worker's PID plus a time window identifies the request a query belongs to.
/// </summary>
public sealed class WindowsConnectionOwners : IConnectionOwners
{
    const int AF_INET = 2;
    const int TCP_TABLE_OWNER_PID_ALL = 5;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int af, int tableClass, uint reserved);

    public (int? Pid, string? Name) Lookup(int clientPort, int serverPort)
    {
        if (!OperatingSystem.IsWindows()) return (null, null);
        try
        {
            var size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            var buf = Marshal.AllocHGlobal(size + 4096);          // table can grow between the two calls
            try
            {
                size += 4096;
                if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0) return (null, null);
                var count = Marshal.ReadInt32(buf);
                // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, owningPid (6 x 4 bytes)
                for (var i = 0; i < count; i++)
                {
                    var row = buf + 4 + i * 24;
                    var local = NetPort(Marshal.ReadInt32(row, 8));
                    var remote = NetPort(Marshal.ReadInt32(row, 16));
                    if (local != clientPort || remote != serverPort) continue;
                    var pid = Marshal.ReadInt32(row, 20);
                    return (pid, NameOf(pid));
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { /* best effort: attribution just falls back to the time window */ }
        return (null, null);
    }

    static int NetPort(int raw) => IPAddress.NetworkToHostOrder((short)(raw & 0xFFFF)) & 0xFFFF;

    static string? NameOf(int pid)
    {
        try { return Process.GetProcessById(pid).ProcessName; } catch { return null; }
    }
}

/// <summary>
/// Linux: finds the connection in /proc/net/tcp, then the process that holds its socket by looking for "socket:[inode]" in
/// each /proc/&lt;pid&gt;/fd. Only the person's own processes can be inspected, which is all the profiler needs.
/// </summary>
public sealed class LinuxConnectionOwners : IConnectionOwners
{
    /// <summary>The socket inode of the TCP connection from <paramref name="clientPort"/> to <paramref name="serverPort"/>, from the text of /proc/net/tcp or tcp6.</summary>
    public static long? FindInode(string procNetTcp, int clientPort, int serverPort)
    {
        foreach (var line in procNetTcp.Split('\n').Skip(1))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 10) continue;                                   // sl local rem st tx:rx tr:when retrnsmt uid timeout inode
            if (PortOf(f[1]) == clientPort && PortOf(f[2]) == serverPort && long.TryParse(f[9], out var inode) && inode != 0) return inode;
        }
        return null;
    }

    static int PortOf(string addr)
    {
        var i = addr.LastIndexOf(':');
        return i >= 0 && int.TryParse(addr[(i + 1)..], System.Globalization.NumberStyles.HexNumber, null, out var p) ? p : -1;
    }

    public (int? Pid, string? Name) Lookup(int clientPort, int serverPort)
    {
        if (!OperatingSystem.IsLinux()) return (null, null);
        try
        {
            long? inode = null;
            foreach (var file in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
                if (File.Exists(file) && (inode = FindInode(File.ReadAllText(file), clientPort, serverPort)) != null) break;
            if (inode == null) return (null, null);
            var target = $"socket:[{inode}]";
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
                try
                {
                    foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")))
                        if (new FileInfo(fd).LinkTarget == target)
                            return (pid, File.ReadAllText(Path.Combine(dir, "comm")).Trim());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* another user's process, or it just ended */ }
            }
        }
        catch { /* best effort: attribution just falls back to the time window */ }
        return (null, null);
    }
}

public static class ConnectionOwners
{
    public static IConnectionOwners Create() =>
        OperatingSystem.IsWindows() ? new WindowsConnectionOwners()
        : OperatingSystem.IsLinux() ? new LinuxConnectionOwners()
        : NullConnectionOwners.Instance;
}
