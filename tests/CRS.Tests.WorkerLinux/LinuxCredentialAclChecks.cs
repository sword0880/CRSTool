using CRS.Worker.Ipc;

internal static class LinuxCredentialAclChecks
{
    internal static void Run()
    {
        // POSIX ACL v2 的文件与目录样本，服务 UID 均为 1000。
        var file = Convert.FromHexString("02000000 01000400FFFFFFFF 02000400E8030000 04000000FFFFFFFF 10000400FFFFFFFF 20000000FFFFFFFF".Replace(" ", ""));
        var directory = Convert.FromHexString("02000000 01000500FFFFFFFF 02000500E8030000 04000000FFFFFFFF 10000500FFFFFFFF 20000000FFFFFFFF".Replace(" ", ""));
        Require(LinuxCredentialAcl.GrantsOnlyServiceRead(file, 1000, 4));
        Require(LinuxCredentialAcl.GrantsOnlyServiceRead(directory, 1000, 5));
        Require(!LinuxCredentialAcl.GrantsOnlyServiceRead(file, 1001, 4));
        Require(!LinuxCredentialAcl.GrantsOnlyServiceRead(file[..^1], 1000, 4));
        Require(!LinuxCredentialAcl.GrantsOnlyServiceRead([.. file, 0, 0, 0, 0, 0, 0, 0, 0], 1000, 4));
        foreach (var (offset, value) in new (int, byte)[] { (0, 3), (14, 6), (22, 4), (30, 6), (38, 4) })
        {
            var modified = file.ToArray();
            modified[offset] = value;
            Require(!LinuxCredentialAcl.GrantsOnlyServiceRead(modified, 1000, 4));
        }
    }

    private static void Require(bool passed)
    {
        if (!passed) throw new InvalidOperationException("Linux 服务凭据 ACL 检查失败。");
    }
}
