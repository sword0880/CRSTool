using System.Data.Common;
using System.Security.Cryptography;
using CRS.Application.Abstractions;
using Dapper;

namespace CRS.Infrastructure;

/// <summary>只接收保险库自身生成并验证过的密文容器，不提供任意文件上传入口。</summary>
internal sealed class WorkspaceVaultArchive(WorkspaceDatabase database) : IEncryptedVaultArchive
{
    private const int Block = 1024 * 1024;
    private const long Limit = 3L * 1024 * 1024 * 1024;

    public async Task<Guid> CreateAsync(IVaultService vault, CancellationToken token)
    {
        var temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".crsbak");
        await vault.BackupAsync(temp, token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var input = File.OpenRead(temp);
                if (input.Length is <= 0 or > Limit) throw new CrsException("加密容器大小无效。");
                using var c = WorkspaceConnections.Open(database, null);
                using var tx = c.BeginTransaction();
                WorkspaceConnections.EnsureSchema(c, tx);
                var id = Guid.NewGuid();
                var scope = "archive." + id.ToString("N");
                var index = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (input.Position < input.Length)
                {
                    token.ThrowIfCancellationRequested();
                    var body = new byte[Math.Min(Block, input.Length - input.Position)];
                    input.ReadExactly(body);
                    hash.AppendData(body);
                    Insert((++index).ToString("D5"), body);
                }
                Insert("00000", hash.GetHashAndReset());
                Read(c, tx, scope, Stream.Null, token);
                token.ThrowIfCancellationRequested();
                tx.Commit();
                return id;

                void Insert(string item, byte[] body)
                {
                    if (c.Execute("INSERT INTO crs_workspace(scope,item,revision,body) VALUES(@scope,@item,1,@body)",
                        new { scope, item, body }, tx) != 1) throw new CrsException("加密归档写入失败。");
                }
            }, token).ConfigureAwait(false);
        }
        finally { File.Delete(temp); }
    }

    public Task ExtractAsync(Guid id, string newFile, CancellationToken token) => Task.Run(() =>
    {
        var path = Path.GetFullPath(newFile);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var c = WorkspaceConnections.Open(database, null);
        using var tx = c.BeginTransaction();
        WorkspaceConnections.EnsureSchema(c, tx);
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Read(c, tx, "archive." + id.ToString("N"), output, token);
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, false);
        }
        finally { File.Delete(temp); }
    }, token);

    private static void Read(DbConnection c, DbTransaction tx, string scope, Stream output, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[]? expected = null;
        var index = 0;
        long size = 0;
        foreach (var (item,body) in c.Query<(string,byte[])>("""
            SELECT item,CASE WHEN length(body) BETWEEN 1 AND @block THEN body ELSE NULL END
            FROM crs_workspace WHERE scope=@scope ORDER BY item
            """, new { scope, block = Block }, tx, buffered: false))
        {
            token.ThrowIfCancellationRequested();
            if (body is null || item != index++.ToString("D5")) throw new CrsException("归档分块缺失或损坏。");
            if (expected is null) { expected = body; continue; }
            size += body.Length;
            if (size > Limit) throw new CrsException("加密归档超过容量上限。");
            hash.AppendData(body);
            output.Write(body);
        }
        if (size == 0 || expected is not { Length: 32 } || !CryptographicOperations.FixedTimeEquals(expected, hash.GetHashAndReset()))
            throw new CrsException("找不到归档或归档摘要校验失败。");
    }
}
