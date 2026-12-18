using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Packages;

public static class WorkerArchive
{
    public static async Task ExtractAsync(string archive, string digest, string destination, CancellationToken token = default)
    {
        UpgradeFiles.RejectLinks(archive);
        UpgradeFiles.RejectLinks(destination);
        await using var input = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 256L * 1024 * 1024 || !UpgradeFiles.Equal(
                Convert.ToHexString(await SHA256.HashDataAsync(input, token)), digest))
            throw new InvalidDataException("Worker 压缩包大小或 SHA-256 不符。");

        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        if (zip.Entries.Count is < 1 or > 10000 || Directory.Exists(destination))
            throw new InvalidDataException("Worker 压缩包条目数或暂存路径无效。");
        Directory.CreateDirectory(destination);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[64 * 1024];
        long remaining = 1024L * 1024 * 1024;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var directory = entry.FullName.EndsWith('/');
            var relative = directory ? entry.FullName[..^1] : entry.FullName;
            if (relative.Contains('\\') || relative.Split('/').Any(segment =>
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(segment, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                throw new InvalidDataException("Worker 压缩包包含无效的 Windows 路径。");

            var path = UpgradeFiles.Child(destination, relative);
            if (!paths.Add(path) || entry.Length > remaining || (directory && entry.Length != 0))
                throw new InvalidDataException("Worker 压缩包包含重复路径或超过展开限制。");
            remaining -= entry.Length;
            if (directory)
            {
                Directory.CreateDirectory(path);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var contents = entry.Open();
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long written = 0;
            while (true)
            {
                var read = await contents.ReadAsync(buffer, token);
                if (read == 0) break;
                written += read;
                if (written > entry.Length)
                    throw new InvalidDataException("Worker 压缩包条目的内容超过声明长度。");
                await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (written != entry.Length)
                throw new InvalidDataException("Worker 压缩包条目不完整。");
        }
    }
}
