using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CRS.Common.Integrity;

[SupportedOSPlatform("linux")]
internal static class LinuxEvidenceLeaseChecks
{
    internal static async Task RunAsync(string workspace, CancellationToken token)
    {
        var root = Directory.CreateDirectory(Path.Combine(workspace, "evidence-lease")).FullName;
        var bytes = "synthetic verified evidence"u8.ToArray();
        var hash = ContentFingerprint.Sha256(bytes);
        var path = Path.Combine(root, "Source.raw");
        var distinct = Path.Combine(root, "source.raw");
        await File.WriteAllBytesAsync(path, bytes, token);
        await File.WriteAllBytesAsync(distinct, [], token);

        await using (var lease = new VerifiedContentLease(2))
        {
            Require(await lease.VerifyAsync(path, hash, 1024, token), "有效原件未取得 Linux 租约。");
            Require(await lease.VerifyAsync(distinct, ContentFingerprint.Sha256([]), 1024, token), "Linux 大小写文件名被误合并。");
            using (lease.PinForCommit()) lease.EnsureCurrent();
            Require(lease.RetainedFiles == 2, "租约未保留两个真实文件。");
            var replacement = Path.Combine(root, "replacement");
            await File.WriteAllBytesAsync(replacement, bytes, token);
            File.Move(replacement, path, overwrite: true);
            Require(!await lease.VerifyAsync(path, hash, 1024, token), "同字节替换复用了原租约的核验结果。");
            RejectCommit(lease);
        }

        await using (var lease = new VerifiedContentLease())
        {
            var modified = File.GetLastWriteTimeUtc(path);
            async Task RewriteDuringHash(CancellationToken cancellation)
            {
                await Task.Delay(30, cancellation); // 跨文件系统时钟粒度后复现重写并恢复 mtime。
                await File.WriteAllBytesAsync(path, bytes, cancellation);
                File.SetLastWriteTimeUtc(path, modified);
            }
            Require(!await lease.VerifyAsync(path, hash, 1024, token, RewriteDuringHash), "散列期间同尺寸重写未被检测。");
        }

        await using (var lease = new VerifiedContentLease())
        {
            var link = Path.Combine(root, "link.raw");
            File.CreateSymbolicLink(link, path);
            Require(!await lease.VerifyAsync(link, hash, 1024, token), "符号链接通过了原件核验。");
            var hardLink = Path.Combine(root, "hard.raw");
            Require(Link(path, hardLink) == 0, "未能构造多链接原件夹具。");
            Require(!await lease.VerifyAsync(path, hash, 1024, token), "多链接原件通过了核验。");
            File.Delete(hardLink);
            var fifo = Path.Combine(root, "fifo");
            Require(CreateFifo(fifo, 0x180) == 0, "未能构造非常规文件夹具。");
            Require(!await lease.VerifyAsync(fifo, hash, 1024, token), "非常规文件通过了原件核验。");
        }

        var pinned = new VerifiedContentLease();
        try
        {
            Require(await pinned.VerifyAsync(path, hash, 1024, token), "新租约应重新接受仍然有效的内容。");
            using var commit = pinned.PinForCommit();
            var disposing = pinned.DisposeAsync().AsTask();
            Require(!disposing.IsCompleted, "租约在正在提交时提前释放。");
            pinned.EnsureCurrent();
            using (var output = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite)) { }
            RejectCommit(pinned);
        }
        finally { await pinned.DisposeAsync(); }
        Require(pinned.RetainedFiles == 0, "提交租约结束后应释放全部文件。");
        Console.WriteLine("Linux 原件租约通过文件替换、散列期间重写、路径类型、提交期间截断与句柄释放检查。");
    }

    private static void RejectCommit(VerifiedContentLease lease)
    {
        try { lease.EnsureCurrent(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("原件已经变化，提交仍然通过。");
    }

    private static void Require(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }

    [DllImport("libc", EntryPoint = "link", ExactSpelling = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string target);

    [DllImport("libc", EntryPoint = "mkfifo", ExactSpelling = true)]
    private static extern int CreateFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
