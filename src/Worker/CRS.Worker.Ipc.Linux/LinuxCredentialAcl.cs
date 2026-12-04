using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CRS.Worker.Ipc;

internal static class LinuxCredentialAcl
{
    private const int HeaderSize = 4;
    private const int EntrySize = 8;
    private const int AclSize = HeaderSize + 5 * EntrySize;

    [SupportedOSPlatform("linux")]
    internal static bool GrantsOnlyServiceRead(string path, uint user, ushort permissions)
    {
        var acl = new byte[AclSize];
        return ReadXattr(path, "system.posix_acl_access", acl, (nuint)acl.Length) == acl.Length &&
            GrantsOnlyServiceRead(acl, user, permissions);
    }

    internal static bool GrantsOnlyServiceRead(ReadOnlySpan<byte> acl, uint user, ushort permissions)
    {
        // Linux POSIX ACL xattr v2。group 位是 ACL mask，必须另行验证实际的 group:: 条目。
        return user != 0 && acl.Length == AclSize && BinaryPrimitives.ReadUInt32LittleEndian(acl) == 2 &&
            EntryIs(acl[4..], 0x01, permissions) && // owner
            EntryIs(acl[12..], 0x02, permissions, user) && // 唯一具名 UID
            EntryIs(acl[20..], 0x04, 0) && // owning group
            EntryIs(acl[28..], 0x10, permissions) && // mask
            EntryIs(acl[36..], 0x20, 0); // other
    }

    private static bool EntryIs(ReadOnlySpan<byte> entry, ushort tag, ushort permissions, uint id = uint.MaxValue) =>
        BinaryPrimitives.ReadUInt16LittleEndian(entry) == tag &&
        BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]) == permissions &&
        BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) == id;

    [DllImport("libc", EntryPoint = "lgetxattr", ExactSpelling = true)]
    private static extern nint ReadXattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [Out] byte[] value, nuint length);
}
