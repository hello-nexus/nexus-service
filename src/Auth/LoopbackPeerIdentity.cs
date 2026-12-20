using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Nexus.Service.Auth;

/// <summary>
/// OS-verified identity of a local loopback TCP peer or named-pipe client.
/// </summary>
public sealed record LoopbackPeerInfo(
    int Pid,
    string UserId,
    int SessionId,
    bool IsAdmin,
    bool IsServiceUser,
    string? ExecutablePath);

public interface ILoopbackPeerResolver
{
    bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer);
}

/// <summary>
/// Resolves the OS-verified caller identity of a loopback TCP connection
/// (Windows GetExtendedTcpTable + kernel token, macOS libproc, Linux /proc/net/tcp{,6}).
/// Fails closed (returns false) whenever the peer cannot be verified by the kernel.
/// </summary>
public sealed class OsLoopbackPeerResolver : ILoopbackPeerResolver
{
    public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer)
    {
        peer = null;
        var remoteIp = ctx.Connection.RemoteIpAddress;
        var localIp = ctx.Connection.LocalIpAddress;
        var remotePort = ctx.Connection.RemotePort;
        var localPort = ctx.Connection.LocalPort;
        if (remoteIp is null || localIp is null || remotePort <= 0 || localPort <= 0)
        {
            return false;
        }

        if (!IPAddress.IsLoopback(remoteIp))
        {
            return false;
        }

        return TryResolveEndpoint(remoteIp, remotePort, localIp, localPort, out peer);
    }

    public static bool TryResolveEndpoint(
        IPAddress remoteIp, int remotePort,
        IPAddress localIp, int localPort,
        out LoopbackPeerInfo? peer)
    {
        peer = null;
        if (remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();
        if (localIp.IsIPv4MappedToIPv6) localIp = localIp.MapToIPv4();

        if (!IPAddress.IsLoopback(remoteIp))
        {
            return false;
        }

#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            return TryResolveWindows(remoteIp, remotePort, localIp, localPort, out peer);
        }
#elif MACOS
        if (OperatingSystem.IsMacOS())
        {
            return TryResolveMac(remoteIp, remotePort, localIp, localPort, out peer);
        }
#elif LINUX
        if (OperatingSystem.IsLinux())
        {
            return TryResolveLinux(remoteIp, remotePort, localIp, localPort, out peer);
        }
#endif
        return false;
    }

#if WINDOWS
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint ErrorInsufficientBuffer = 122;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;
    private const int TokenGroupsClass = 2;
    private const int TokenSessionIdClass = 12;
    private const int TokenElevationTypeClass = 18;
    private const int TokenLinkedTokenClass = 19;
    private const int TokenElevationTypeLimited = 3;
    private const uint SeGroupEnabled = 0x00000004;
    private const uint SeGroupUseForDenyOnly = 0x00000010;
    private const string LocalSystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";

    private static readonly Lazy<string?> CurrentProcessSid = new(ReadCurrentProcessSid);

    private static string? ReadCurrentProcessSid()
    {
        var hProc = OpenProcess(ProcessQueryLimitedInformation, false, (uint)Environment.ProcessId);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(hProc, TokenQuery, out var hToken))
                return null;
            try
            {
                return TryReadTokenUserSid(hToken, out var sid) ? sid : null;
            }
            finally
            {
                CloseHandle(hToken);
            }
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static bool TryResolveWindows(
        IPAddress clientIp, int clientPort,
        IPAddress serverIp, int serverPort,
        out LoopbackPeerInfo? peer)
    {
        peer = null;
        uint pid;
        if (clientIp.AddressFamily == AddressFamily.InterNetwork && serverIp.AddressFamily == AddressFamily.InterNetwork)
        {
            if (!TryFindWindowsTcp4Pid(clientIp, clientPort, serverIp, serverPort, out pid))
                return false;
        }
        else if (clientIp.AddressFamily == AddressFamily.InterNetworkV6 && serverIp.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (!TryFindWindowsTcp6Pid(clientIp, clientPort, serverIp, serverPort, out pid))
                return false;
        }
        else
        {
            return false;
        }

        return TryGetProcessIdentity(pid, out peer);
    }

    /// <summary>
    /// Extracts the kernel-verified SID, WTS session id, admin membership (including UAC
    /// split-token admin), and image path for a live Windows process. Shared by TCP peer
    /// resolution and the helper named-pipe handshake.
    /// </summary>
    internal static bool TryGetProcessIdentity(uint pid, out LoopbackPeerInfo? info)
    {
        info = null;
        if (pid == 0) return false;

        var hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProc == IntPtr.Zero) return false;
        try
        {
            var exePath = QueryProcessImagePath(hProc);
            if (!OpenProcessToken(hProc, TokenQuery, out var hToken))
                return false;
            try
            {
                if (!TryReadTokenUserSid(hToken, out var sid) || string.IsNullOrEmpty(sid))
                    return false;
                if (!TryReadTokenSessionId(hToken, out var sessionId))
                    return false;
                var isAdmin = CheckTokenIsAdmin(hToken, sid);
                var currentSid = CurrentProcessSid.Value;
                var isServiceUser = string.Equals(sid, LocalSystemSid, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(currentSid) && string.Equals(sid, currentSid, StringComparison.OrdinalIgnoreCase));

                info = new LoopbackPeerInfo((int)pid, sid, sessionId, isAdmin, isServiceUser, exePath);
                return true;
            }
            finally
            {
                CloseHandle(hToken);
            }
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static unsafe bool TryFindWindowsTcp4Pid(
        IPAddress clientIp, int clientPort, IPAddress serverIp, int serverPort, out uint pid)
    {
        pid = 0;
        var clientBytes = clientIp.GetAddressBytes();
        var serverBytes = serverIp.GetAddressBytes();
        var wantLocalAddr = BitConverter.ToUInt32(clientBytes, 0);
        var wantRemoteAddr = BitConverter.ToUInt32(serverBytes, 0);

        int size = 0;
        var err = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
        if (err != ErrorInsufficientBuffer && err != 0) return false;
        if (size <= 0) return false;

        var buf = Marshal.AllocHGlobal(size);
        try
        {
            err = GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
            if (err != 0) return false;

            var count = Marshal.ReadInt32(buf, 0);
            const int rowSize = 24; // MIB_TCPROW_OWNER_PID: 6 * uint32
            for (int i = 0; i < count; i++)
            {
                var offset = 4 + i * rowSize;
                if (offset + rowSize > size) break;

                // Client row: local == server's remote, remote == server's local
                var localAddr = (uint)Marshal.ReadInt32(buf, offset + 4);
                var localPortNet = (ushort)Marshal.ReadInt32(buf, offset + 8);
                var remoteAddr = (uint)Marshal.ReadInt32(buf, offset + 12);
                var remotePortNet = (ushort)Marshal.ReadInt32(buf, offset + 16);
                var rowPid = (uint)Marshal.ReadInt32(buf, offset + 20);

                var lPort = BinaryPrimitives.ReverseEndianness(localPortNet);
                var rPort = BinaryPrimitives.ReverseEndianness(remotePortNet);
                if (localAddr == wantLocalAddr && lPort == clientPort &&
                    remoteAddr == wantRemoteAddr && rPort == serverPort)
                {
                    pid = rowPid;
                    return true;
                }
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static unsafe bool TryFindWindowsTcp6Pid(
        IPAddress clientIp, int clientPort, IPAddress serverIp, int serverPort, out uint pid)
    {
        pid = 0;
        var clientBytes = clientIp.GetAddressBytes();
        var serverBytes = serverIp.GetAddressBytes();

        int size = 0;
        var err = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet6, TcpTableOwnerPidConnections, 0);
        if (err != ErrorInsufficientBuffer && err != 0) return false;
        if (size <= 0) return false;

        var buf = Marshal.AllocHGlobal(size);
        try
        {
            err = GetExtendedTcpTable(buf, ref size, false, AfInet6, TcpTableOwnerPidConnections, 0);
            if (err != 0) return false;

            var count = Marshal.ReadInt32(buf, 0);
            // MIB_TCP6ROW_OWNER_PID: 16 localAddr + 4 localScope + 4 localPort + 16 remoteAddr + 4 remoteScope + 4 remotePort + 4 state + 4 pid = 56
            const int rowSize = 56;
            for (int i = 0; i < count; i++)
            {
                var offset = 4 + i * rowSize;
                if (offset + rowSize > size) break;

                var localPortNet = (ushort)Marshal.ReadInt32(buf, offset + 20);
                var remotePortNet = (ushort)Marshal.ReadInt32(buf, offset + 44);
                var lPort = BinaryPrimitives.ReverseEndianness(localPortNet);
                var rPort = BinaryPrimitives.ReverseEndianness(remotePortNet);
                if (lPort != clientPort || rPort != serverPort) continue;

                var localSpan = new ReadOnlySpan<byte>((byte*)buf + offset, 16);
                var remoteSpan = new ReadOnlySpan<byte>((byte*)buf + offset + 24, 16);
                if (localSpan.SequenceEqual(clientBytes) && remoteSpan.SequenceEqual(serverBytes))
                {
                    pid = (uint)Marshal.ReadInt32(buf, offset + 52);
                    return true;
                }
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static string? QueryProcessImagePath(IntPtr hProc)
    {
        var chars = new char[1024];
        uint len = (uint)chars.Length;
        return QueryFullProcessImageNameW(hProc, 0, chars, ref len) && len > 0
            ? new string(chars, 0, (int)len)
            : null;
    }

    private static bool TryReadTokenUserSid(IntPtr hToken, out string sid)
    {
        sid = "";
        GetTokenInformation(hToken, TokenUserClass, IntPtr.Zero, 0, out var needed);
        if (needed <= 0) return false;

        var buf = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(hToken, TokenUserClass, buf, needed, out _))
                return false;
            var sidPtr = Marshal.ReadIntPtr(buf, 0);
            return TryConvertSidToString(sidPtr, out sid);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool TryReadTokenSessionId(IntPtr hToken, out int sessionId)
    {
        sessionId = -1;
        var buf = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            if (!GetTokenInformation(hToken, TokenSessionIdClass, buf, sizeof(int), out _))
                return false;
            sessionId = Marshal.ReadInt32(buf);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool CheckTokenIsAdmin(IntPtr hToken, string userSid)
    {
        if (string.Equals(userSid, LocalSystemSid, StringComparison.OrdinalIgnoreCase))
            return true;

        // Check TokenGroups for BUILTIN\Administrators (S-1-5-32-544).
        // Enabled = elevated admin. UseForDenyOnly + TokenElevationTypeLimited = UAC split-token
        // admin (normal desktop app launched by an administrator user). Standard users never have
        // S-1-5-32-544 in TokenGroups at all.
        if (TokenHasAdminGroup(hToken, allowDenyOnly: false))
            return true;

        var elevBuf = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            if (GetTokenInformation(hToken, TokenElevationTypeClass, elevBuf, sizeof(int), out _)
                && Marshal.ReadInt32(elevBuf) == TokenElevationTypeLimited)
            {
                // Prefer checking the kernel-linked elevated token when privilege permits (SYSTEM service).
                var linkedBuf = Marshal.AllocHGlobal(IntPtr.Size);
                try
                {
                    if (GetTokenInformation(hToken, TokenLinkedTokenClass, linkedBuf, IntPtr.Size, out _))
                    {
                        var hLinked = Marshal.ReadIntPtr(linkedBuf);
                        if (hLinked != IntPtr.Zero)
                        {
                            try { return TokenHasAdminGroup(hLinked, allowDenyOnly: false); }
                            finally { CloseHandle(hLinked); }
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(linkedBuf);
                }

                // Fallback for non-elevated dev/test runs without SeTcbPrivilege:
                // TokenElevationTypeLimited + Administrators SID present as deny-only.
                return TokenHasAdminGroup(hToken, allowDenyOnly: true);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(elevBuf);
        }

        return false;
    }

    private static bool TokenHasAdminGroup(IntPtr hToken, bool allowDenyOnly)
    {
        GetTokenInformation(hToken, TokenGroupsClass, IntPtr.Zero, 0, out var needed);
        if (needed <= 0) return false;

        var buf = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(hToken, TokenGroupsClass, buf, needed, out _))
                return false;

            var groupCount = Marshal.ReadInt32(buf, 0);
            // TOKEN_GROUPS: DWORD GroupCount; SID_AND_ATTRIBUTES Groups[] (aligned to IntPtr.Size)
            var entryOffset = IntPtr.Size;
            var entrySize = IntPtr.Size * 2; // IntPtr Sid + uint Attributes (padded to pointer alignment)
            for (int i = 0; i < groupCount; i++)
            {
                var off = entryOffset + i * entrySize;
                if (off + entrySize > needed) break;
                var sidPtr = Marshal.ReadIntPtr(buf, off);
                var attrs = (uint)Marshal.ReadInt32(buf, off + IntPtr.Size);
                var enabled = (attrs & SeGroupEnabled) != 0;
                var denyOnly = allowDenyOnly && (attrs & SeGroupUseForDenyOnly) != 0;
                if (!enabled && !denyOnly) continue;
                if (TryConvertSidToString(sidPtr, out var sidStr)
                    && string.Equals(sidStr, AdministratorsSid, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool TryConvertSidToString(IntPtr sidPtr, out string sid)
    {
        sid = "";
        if (sidPtr == IntPtr.Zero) return false;
        if (!ConvertSidToStringSidW(sidPtr, out var strPtr) || strPtr == IntPtr.Zero)
            return false;
        try
        {
            sid = Marshal.PtrToStringUni(strPtr) ?? "";
            return sid.Length > 0;
        }
        finally
        {
            LocalFree(strPtr);
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable, ref int pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        int ulAf, int tableClass, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
#endif

#if MACOS
    private const uint ProcAllPids = 1;
    private const uint ProcUidOnly = 4;
    private const int ProcPidListFds = 1;
    private const int ProcPidTBsdInfo = 3;
    private const int ProcPidFdSocketInfo = 3;
    private const uint ProxFdTypeSocket = 2;
    private const int SockInfoTcp = 2;
    private const int SizeOfProcFdInfo = 8;
    private const int SizeOfProcBsdInfo = 136;
    private const int OffsetBsdUid = 20;
    private const int SizeOfSocketFdInfo = 792;
    private const int OffsetSoiKind = 256;
    private const int OffsetInsiFport = 264;
    private const int OffsetInsiLport = 268;
    private const int OffsetInsiVflag = 288;
    private const int OffsetInsiFaddrV4 = 308;
    private const int OffsetInsiFaddrV6 = 296;
    private const int OffsetInsiLaddrV4 = 324;
    private const int OffsetInsiLaddrV6 = 312;
    private const byte IniIpv4 = 1;
    private const byte IniIpv6 = 2;

    private static unsafe bool TryResolveMac(
        IPAddress clientIp, int clientPort,
        IPAddress serverIp, int serverPort,
        out LoopbackPeerInfo? peer)
    {
        peer = null;
        var myUid = geteuid();
        var pidType = myUid == 0 ? ProcAllPids : ProcUidOnly;
        var typeInfo = myUid == 0 ? 0u : myUid;

        var bytesNeeded = proc_listpids(pidType, typeInfo, IntPtr.Zero, 0);
        if (bytesNeeded <= 0) return false;

        var capacity = (bytesNeeded / sizeof(int)) + 64;
        var pids = new int[capacity];
        int actualBytes;
        fixed (int* pPids = pids)
        {
            actualBytes = proc_listpids(pidType, typeInfo, (IntPtr)pPids, capacity * sizeof(int));
        }
        if (actualBytes <= 0) return false;

        var pidCount = actualBytes / sizeof(int);
        var wantIpv4 = clientIp.AddressFamily == AddressFamily.InterNetwork;
        var clientAddrBytes = clientIp.GetAddressBytes();
        var serverAddrBytes = serverIp.GetAddressBytes();

        // Check our own process first (common for self-calls / in-process tests), then all others.
        var myPid = Environment.ProcessId;
        if (TryMatchMacPid(myPid, wantIpv4, clientAddrBytes, clientPort, serverAddrBytes, serverPort, myUid, out peer))
            return true;

        for (int i = 0; i < pidCount; i++)
        {
            var pid = pids[i];
            if (pid <= 0 || pid == myPid) continue;
            if (TryMatchMacPid(pid, wantIpv4, clientAddrBytes, clientPort, serverAddrBytes, serverPort, myUid, out peer))
                return true;
        }
        return false;
    }

    private static unsafe bool TryMatchMacPid(
        int pid, bool wantIpv4,
        byte[] clientAddrBytes, int clientPort,
        byte[] serverAddrBytes, int serverPort,
        uint serviceUid,
        out LoopbackPeerInfo? peer)
    {
        peer = null;
        var fdBytes = proc_pidinfo(pid, ProcPidListFds, 0, IntPtr.Zero, 0);
        if (fdBytes <= 0) return false;

        var fdBuf = new byte[fdBytes + SizeOfProcFdInfo * 8];
        int actualFdBytes;
        fixed (byte* pFd = fdBuf)
        {
            actualFdBytes = proc_pidinfo(pid, ProcPidListFds, 0, (IntPtr)pFd, fdBuf.Length);
        }
        if (actualFdBytes <= 0) return false;

        var fdCount = actualFdBytes / SizeOfProcFdInfo;
        var sockBuf = stackalloc byte[SizeOfSocketFdInfo];

        for (int i = 0; i < fdCount; i++)
        {
            var off = i * SizeOfProcFdInfo;
            var fdType = BitConverter.ToUInt32(fdBuf, off + 4);
            if (fdType != ProxFdTypeSocket) continue;

            var fd = BitConverter.ToInt32(fdBuf, off);
            var n = proc_pidfdinfo(pid, fd, ProcPidFdSocketInfo, (IntPtr)sockBuf, SizeOfSocketFdInfo);
            if (n < SizeOfSocketFdInfo) continue;

            var soiKind = *(int*)(sockBuf + OffsetSoiKind);
            if (soiKind != SockInfoTcp) continue;

            // Ports in insi_lport / insi_fport are network byte order in the low 16 bits.
            var lPort = BinaryPrimitives.ReverseEndianness((ushort)(*(int*)(sockBuf + OffsetInsiLport)));
            var fPort = BinaryPrimitives.ReverseEndianness((ushort)(*(int*)(sockBuf + OffsetInsiFport)));
            if (lPort != clientPort || fPort != serverPort) continue;

            var vflag = sockBuf[OffsetInsiVflag];
            bool addrMatch;
            if (wantIpv4)
            {
                if ((vflag & IniIpv4) == 0) continue;
                var lAddr = new ReadOnlySpan<byte>(sockBuf + OffsetInsiLaddrV4, 4);
                var fAddr = new ReadOnlySpan<byte>(sockBuf + OffsetInsiFaddrV4, 4);
                addrMatch = lAddr.SequenceEqual(clientAddrBytes) && fAddr.SequenceEqual(serverAddrBytes);
            }
            else
            {
                if ((vflag & IniIpv6) == 0) continue;
                var lAddr = new ReadOnlySpan<byte>(sockBuf + OffsetInsiLaddrV6, 16);
                var fAddr = new ReadOnlySpan<byte>(sockBuf + OffsetInsiFaddrV6, 16);
                addrMatch = lAddr.SequenceEqual(clientAddrBytes) && fAddr.SequenceEqual(serverAddrBytes);
            }

            if (!addrMatch) continue;

            // Matched the exact loopback TCP peer socket! Read process UID & path.
            var bsdBuf = stackalloc byte[SizeOfProcBsdInfo];
            if (proc_pidinfo(pid, ProcPidTBsdInfo, 0, (IntPtr)bsdBuf, SizeOfProcBsdInfo) < SizeOfProcBsdInfo)
                return false;

            var uid = *(uint*)(bsdBuf + OffsetBsdUid);
            string? exePath = null;
            var pathBuf = new byte[4096];
            fixed (byte* pPath = pathBuf)
            {
                var pathLen = proc_pidpath(pid, (IntPtr)pPath, (uint)pathBuf.Length);
                if (pathLen > 0)
                    exePath = Encoding.UTF8.GetString(pathBuf, 0, pathLen);
            }

            var isServiceUser = uid == serviceUid;
            // On macOS, Nexus runs as a user LaunchAgent (non-root); the owning user controls
            // their own user-mode service. If ever run as root, only root is admin.
            var isAdmin = serviceUid == 0 ? uid == 0 : isServiceUser;
            peer = new LoopbackPeerInfo(pid, uid.ToString(CultureInfo.InvariantCulture), -1, isAdmin, isServiceUser, exePath);
            return true;
        }
        return false;
    }

    [DllImport("libproc.dylib")]
    private static extern int proc_listpids(uint type, uint typeinfo, IntPtr buffer, int buffersize);

    [DllImport("libproc.dylib")]
    private static extern int proc_pidinfo(int pid, int flavor, ulong arg, IntPtr buffer, int buffersize);

    [DllImport("libproc.dylib")]
    private static extern int proc_pidfdinfo(int pid, int fd, int flavor, IntPtr buffer, int buffersize);

    [DllImport("libproc.dylib")]
    private static extern int proc_pidpath(int pid, IntPtr buffer, uint buffersize);

    [DllImport("libc")]
    private static extern uint geteuid();
#endif

#if LINUX
    private static bool TryResolveLinux(
        IPAddress clientIp, int clientPort,
        IPAddress serverIp, int serverPort,
        out LoopbackPeerInfo? peer)
    {
        peer = null;
        if (!TryFindLinuxPeerSocket("/proc/net/tcp", "/proc/net/tcp6", clientIp, clientPort, serverIp, serverPort, out var uid, out var inode))
        {
            return false;
        }

        var (pid, exePath) = TryFindPidForSocketInode(inode, uid);
        var myUid = geteuid();
        var isServiceUser = uid == myUid;
        var isAdmin = Nexus.Service.Platform.Linux.LinuxSession.IsRootDaemon
            ? (uid == 0 || IsLinuxAdminUid(uid))
            : isServiceUser;

        peer = new LoopbackPeerInfo(pid, uid.ToString(CultureInfo.InvariantCulture), -1, isAdmin, isServiceUser, exePath);
        return true;
    }

    internal static bool TryFindLinuxPeerSocket(
        string procNetTcpPath, string procNetTcp6Path,
        IPAddress clientIp, int clientPort,
        IPAddress serverIp, int serverPort,
        out uint uid, out string inode)
    {
        if (clientIp.AddressFamily != AddressFamily.InterNetwork)
            return TryFindLinuxProcNetTcpEntry(procNetTcp6Path, clientIp, clientPort, serverIp, serverPort, out uid, out inode);
        // A dual-mode IPv6 client (.NET TcpClient/HttpClient) connected to an IPv4 address is listed only in tcp6, as ::ffff:a.b.c.d.
        return TryFindLinuxProcNetTcpEntry(procNetTcpPath, clientIp, clientPort, serverIp, serverPort, out uid, out inode)
            || TryFindLinuxProcNetTcpEntry(procNetTcp6Path, clientIp.MapToIPv6(), clientPort, serverIp.MapToIPv6(), serverPort, out uid, out inode);
    }

    internal static bool TryFindLinuxProcNetTcpEntry(
        string procNetTcpPath,
        IPAddress clientIp, int clientPort,
        IPAddress serverIp, int serverPort,
        out uint uid, out string inode)
    {
        uid = 0;
        inode = "";
        try
        {
            var wantLocal = FormatProcNetEndpoint(clientIp, clientPort);
            var wantRemote = FormatProcNetEndpoint(serverIp, serverPort);
            foreach (var raw in File.ReadLines(procNetTcpPath))
            {
                var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 10) continue;
                // parts[1] = local_address, parts[2] = rem_address, parts[3] = st, parts[7] = uid, parts[9] = inode
                if (string.Equals(parts[1], wantLocal, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(parts[2], wantRemote, StringComparison.OrdinalIgnoreCase) &&
                    parts[9] != "0" && // TIME_WAIT rows carry uid 0 and inode 0
                    uint.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out uid))
                {
                    inode = parts[9];
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    internal static string FormatProcNetEndpoint(IPAddress ip, int port)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
        {
            // /proc/net/tcp stores IPv4 as host-endian 32-bit hex (little-endian on x86_64/arm64).
            var word = BitConverter.ToUInt32(bytes, 0);
            return $"{word:X8}:{port:X4}";
        }
        // /proc/net/tcp6 stores IPv6 as four 32-bit host-endian hex words.
        var w0 = BitConverter.ToUInt32(bytes, 0);
        var w1 = BitConverter.ToUInt32(bytes, 4);
        var w2 = BitConverter.ToUInt32(bytes, 8);
        var w3 = BitConverter.ToUInt32(bytes, 12);
        return $"{w0:X8}{w1:X8}{w2:X8}{w3:X8}:{port:X4}";
    }

    private static (int Pid, string? ExePath) TryFindPidForSocketInode(string inode, uint socketUid)
    {
        if (string.IsNullOrEmpty(inode) || inode == "0") return (0, null);
        var target = $"socket:[{inode}]";
        try
        {
            foreach (var procDir in Directory.EnumerateDirectories("/proc"))
            {
                var name = Path.GetFileName(procDir);
                if (!int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                    continue;
                var fdDir = Path.Combine(procDir, "fd");
                try
                {
                    foreach (var fdLink in Directory.EnumerateFileSystemEntries(fdDir))
                    {
                        var link = new FileInfo(fdLink).LinkTarget; // raw readlink text; ResolveLinkTarget().FullName prefixes the fd directory
                        if (string.Equals(link, target, StringComparison.Ordinal))
                        {
                            // An inherited fd can sit in another user's process; only a holder owned by the socket's uid names the caller.
                            if (LinuxProcessEffectiveUid(procDir) != socketUid)
                                break;
                            string? exe = null;
                            try { exe = File.ResolveLinkTarget(Path.Combine(procDir, "exe"), returnFinalTarget: true)?.FullName; }
                            catch { }
                            return (pid, exe);
                        }
                    }
                }
                catch { /* process exited or permission denied */ }
            }
        }
        catch { }
        return (0, null);
    }

    private static uint? LinuxProcessEffectiveUid(string procDir)
    {
        foreach (var line in File.ReadLines(Path.Combine(procDir, "status")))
        {
            if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return f.Length > 2 && uint.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var euid) ? euid : null;
        }
        return null;
    }

    internal static bool IsLinuxAdminUid(uint uid)
    {
        if (uid == 0) return true;
        try
        {
            string? userName = null;
            uint primaryGid = uint.MaxValue;
            foreach (var line in File.ReadLines("/etc/passwd"))
            {
                var parts = line.Split(':');
                if (parts.Length >= 4 &&
                    uint.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) &&
                    u == uid)
                {
                    userName = parts[0];
                    uint.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out primaryGid);
                    break;
                }
            }
            if (string.IsNullOrEmpty(userName)) return false;

            foreach (var line in File.ReadLines("/etc/group"))
            {
                var parts = line.Split(':');
                if (parts.Length < 4) continue;
                var groupName = parts[0];
                if (!string.Equals(groupName, "sudo", StringComparison.Ordinal) &&
                    !string.Equals(groupName, "wheel", StringComparison.Ordinal) &&
                    !string.Equals(groupName, "admin", StringComparison.Ordinal))
                {
                    continue;
                }
                if (uint.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gid) && gid == primaryGid)
                    return true;
                foreach (var member in parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (string.Equals(member.Trim(), userName, StringComparison.Ordinal))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    [DllImport("libc")]
    private static extern uint geteuid();
#endif
}
