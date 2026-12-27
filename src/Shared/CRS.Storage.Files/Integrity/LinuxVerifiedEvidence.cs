using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CRS.IO;
using Microsoft.Win32.SafeHandles;

namespace CRS.Common.Integrity;

/// <summary>为私有的内容寻址原件库核对文件身份。已发布的原件由应用只增量写入。</summary>
internal static class LinuxVerifiedEvidence
{
    private const int CurrentDirectory = -100;
    private const int NoFollow = 0x100;
    private const int EmptyPath = 0x1000;
    private const uint Fields = 0x3cf; // 类型、权限、链接数、UID、大小、修改时间、状态变化时间和 inode
    private const int NonBlockingCloseOnExec = (1 << 11) | (1 << 19);

    [SupportedOSPlatform("linux")]
    internal static FileStream Open(string path, out Identity identity)
    {
        PhysicalPathGuard.RejectLinks(path);
        // 先拒绝非常规文件，再以非阻塞、禁止跟随链接的方式打开，复核句柄仍是刚才的原件。
        if (ReadPath(path) is not { } expected) throw new IOException("原件身份或权限无效。");
        var noFollow = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 1 << 17,
            Architecture.Arm64 => 1 << 15,
            _ => throw new PlatformNotSupportedException("当前 Linux 架构尚未支持原件身份检查。")
        };
        var descriptor = OpenRead(path, NonBlockingCloseOnExec | noFollow);
        if (descriptor < 0) throw new IOException("无法打开原件。");
        var handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
        try
        {
            if (ReadStatus(descriptor, "", EmptyPath) != expected)
                throw new IOException("原件在打开时发生变化。");
            var stream = new FileStream(handle, FileAccess.Read, 1, isAsync: false);
            identity = expected;
            return stream;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("linux")]
    internal static bool Matches(string path, Identity expected)
    {
        try
        {
            PhysicalPathGuard.RejectLinks(path);
            return ReadPath(path) == expected;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static Identity? ReadPath(string path) => ReadStatus(CurrentDirectory, path, NoFollow);

    private static Identity? ReadStatus(int directory, string path, int flags)
    {
        if (StatExtended(directory, path, flags, Fields, out var status) != 0 || (status.Mask & Fields) != Fields ||
            (status.Mode & 0xf000) != 0x8000 || (status.Mode & 0x12) != 0 || status.LinkCount != 1 || status.UserId != EffectiveUser())
            return null;
        return new(status.Inode, status.Size, status.DeviceMajor, status.DeviceMinor, status.ChangeSeconds, status.ChangeNanoseconds,
            status.ModificationSeconds, status.ModificationNanoseconds, status.Mode);
    }

    internal readonly record struct Identity(ulong Inode, ulong Size, uint DeviceMajor, uint DeviceMinor,
        long ChangeSeconds, uint ChangeNanoseconds, long ModificationSeconds, uint ModificationNanoseconds, ushort Mode);

    // Linux UAPI 的 statx 布局在 x64 与 arm64 相同，保留完整输出空间。
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Status
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(20)] public uint UserId;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] public long ChangeSeconds;
        [FieldOffset(104)] public uint ChangeNanoseconds;
        [FieldOffset(112)] public long ModificationSeconds;
        [FieldOffset(120)] public uint ModificationNanoseconds;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    [DllImport("libc", EntryPoint = "open", ExactSpelling = true)]
    private static extern int OpenRead([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx", ExactSpelling = true)]
    private static extern int StatExtended(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags,
        uint mask, out Status status);

    [DllImport("libc", EntryPoint = "geteuid", ExactSpelling = true)]
    private static extern uint EffectiveUser();
}
