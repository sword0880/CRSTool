using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CRS.Worker.Ipc;

[SupportedOSPlatform("linux")]
internal static class LinuxSocketIdentity
{
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;
    private const int AtCurrentDirectory = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatTypeModeAndUid = 0x01 | 0x02 | 0x08;
    private const ushort FileTypeMask = 0xf000;
    private const ushort DirectoryType = 0x4000;
    private const ushort RegularFileType = 0x8000;
    private const ushort PermissionsMask = 0x0fff;
    private const ushort PrivateDirectory = 0x1c0; // 0700
    private const ushort ReadOnlyDirectory = 0x140; // 0500
    private const ushort GroupOrOtherWrite = 0x12; // 0022
    private const ushort Sticky = 0x200;

    internal static uint CurrentUser => GetEffectiveUser();

    internal static UnixDomainSocketEndPoint HealthEndpoint(string runtimeDirectory) =>
        new(Path.Combine(RequirePrivateDirectory(runtimeDirectory), "worker-health.sock"));

    internal static UnixDomainSocketEndPoint ControlEndpoint(string runtimeDirectory, uint serviceUser)
    {
        if (serviceUser == 0) throw new ArgumentOutOfRangeException(nameof(serviceUser), "管理端点必须属于非 root Worker 服务账号。");
        return new(Path.Combine(RequireDirectory(runtimeDirectory, serviceUser, credentials: false), "worker-control.sock"));
    }

    internal static string RequirePrivateDirectory(string path) => RequireDirectory(path, CurrentUser, credentials: false);

    internal static string RequireCredentialDirectory(string path) => RequireDirectory(path, CurrentUser, credentials: true);

    private static string RequireDirectory(string path, uint user, bool credentials)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Worker 目录必须是绝对路径。", nameof(path));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var ancestors = new Stack<string>();
        for (var directory = full; directory is not null; directory = Path.GetDirectoryName(directory))
            ancestors.Push(directory);

        // 从根向下核验所有父目录，防止其他 UID 替换入口路径。/tmp 这样的 sticky 父目录可保护已验证的所有者。
        foreach (var directory in ancestors)
        {
            if (StatExtended(AtCurrentDirectory, directory, AtSymlinkNoFollow, StatTypeModeAndUid, out var status) != 0 ||
                (status.Mask & StatTypeModeAndUid) != StatTypeModeAndUid || (status.Mode & FileTypeMask) != DirectoryType)
                throw new UnauthorizedAccessException("Worker 运行路径必须由可验证的普通目录构成。");

            if (directory == full)
            {
                var mode = status.Mode & PermissionsMask;
                var owned = status.UserId == user && (mode == PrivateDirectory || (credentials && mode == ReadOnlyDirectory));
                // systemd 可保留 root 所有权，用一个具名服务 UID 授予 r-x。
                var managed = credentials && status.UserId == 0 && mode == 0x168 &&
                    LinuxCredentialAcl.GrantsOnlyServiceRead(directory, user, permissions: 5); // 0550
                if (!owned && !managed)
                    throw new UnauthorizedAccessException("Worker 目录的所有者或权限不符合用途。");
            }
            else if ((status.UserId != 0 && status.UserId != user) ||
                ((status.Mode & GroupOrOtherWrite) != 0 && (status.Mode & Sticky) == 0))
                throw new UnauthorizedAccessException("Worker 运行目录的上级路径允许其他 UID 替换入口。");
        }

        return full;
    }

    internal static void RequireCredentialFile(string path)
    {
        const uint linkCount = 0x04;
        const uint fields = StatTypeModeAndUid | linkCount;
        if (StatExtended(AtCurrentDirectory, path, AtSymlinkNoFollow, fields, out var status) != 0 ||
            (status.Mask & fields) != fields || (status.Mode & FileTypeMask) != RegularFileType || status.LinkCount != 1)
            throw new UnauthorizedAccessException("Worker 密钥必须是无其他链接的常规文件。");
        var user = CurrentUser;
        var mode = status.Mode & PermissionsMask;
        if (status.UserId == user && mode is 0x100 or 0x180) return; // 0400 或 0600
        if (status.UserId == 0 && mode == 0x120 && LinuxCredentialAcl.GrantsOnlyServiceRead(path, user, permissions: 4)) return; // 0440
        throw new UnauthorizedAccessException("Worker 密钥只允许服务 UID 读取。");
    }

    internal static void RequireSnapshotEntry(string path, bool directory)
    {
        const uint fields = StatTypeModeAndUid | 0x04; // 包括链接计数
        if (StatExtended(AtCurrentDirectory, path, AtSymlinkNoFollow, fields, out var status) != 0 ||
            (status.Mask & fields) != fields || (status.Mode & FileTypeMask) != (directory ? DirectoryType : RegularFileType) ||
            status.UserId != CurrentUser || (status.Mode & GroupOrOtherWrite) != 0 || (!directory && status.LinkCount != 1))
            throw new UnauthorizedAccessException("恢复包包含权限不安全的目录、链接或非常规文件。");
    }

    internal static (int ProcessId, uint UserId) ReadPeer(Socket socket)
    {
        var expectedSize = (uint)Marshal.SizeOf<PeerCredentials>();
        var size = expectedSize;
        if (GetSocketOption(socket.SafeHandle, SolSocket, SoPeerCred, out var credentials, ref size) != 0)
            throw new IOException("无法校验 Worker 本机通信对端身份。", new Win32Exception(Marshal.GetLastPInvokeError()));
        if (size != expectedSize || credentials.ProcessId <= 0)
            throw new UnauthorizedAccessException("Worker 本机通信缺少有效对端凭据。");
        return (credentials.ProcessId, credentials.UserId);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PeerCredentials
    {
        public int ProcessId;
        public uint UserId;
        public uint GroupId;
    }

    // Linux UAPI struct statx 固定为 256 字节。这里只读取调用所请求字段的固定偏移。
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(20)] public uint UserId;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "geteuid", ExactSpelling = true)]
    private static extern uint GetEffectiveUser();

    [DllImport("libc", EntryPoint = "getsockopt", ExactSpelling = true, SetLastError = true)]
    private static extern int GetSocketOption(SafeSocketHandle socket, int level, int option, out PeerCredentials value, ref uint length);

    [DllImport("libc", EntryPoint = "statx", ExactSpelling = true)]
    private static extern int StatExtended(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out FileStatus status);
}
