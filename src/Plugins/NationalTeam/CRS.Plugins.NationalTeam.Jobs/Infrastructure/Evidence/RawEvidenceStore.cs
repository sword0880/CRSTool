using System.IO;
using System.Security.Cryptography;
using CRS.Common.Integrity;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Domain;
namespace CRS.Plugins.NationalTeamWatch.Infrastructure;
/// <summary>SHA-256内容寻址存证；保存、核验和导出均保留原始字节。</summary>
public sealed class RawEvidenceStore(string root,Action? beforeWrite=null,Func<string,Stream>? openRead=null) : IRawEvidenceStore,IRawEvidenceVerifier,IRawEvidenceStability
{
    private readonly object retentionGate=new();
    private string? retentionMarker;
    internal bool DiscardsPayloads=>retentionMarker is not null&&File.Exists(retentionMarker);
    internal void ConfigureRetention(string pluginDirectory)
        =>retentionMarker=CRS.IO.PhysicalPathGuard.Child(pluginDirectory,CRS.Maintenance.NationalTeamRawRetention.DisabledMarker);

    internal void DisableRetention()
    {
        lock(retentionGate)
        {
            var marker=retentionMarker??throw new InvalidOperationException("未配置原件留存策略。");
            if(File.Exists(marker))return;
            using var stream=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            stream.Write("discard-v1\n"u8);
            stream.Flush(true);
        }
    }

    internal (int Files,long Bytes) RemoveRetainedFiles(CancellationToken token)
    {
        lock(retentionGate)
        {
            if(!DiscardsPayloads||!Directory.Exists(root))return (0,0);
            var files=new List<FileInfo>();
            var directories=new List<DirectoryInfo>{new(root)};
            for(var index=0;index<directories.Count;index++)
            {
                var directory=directories[index];
                foreach(var entry in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    _=CRS.IO.PhysicalPathGuard.Child(root,Path.GetRelativePath(root,entry.FullName));
                    if(entry is DirectoryInfo child)directories.Add(child);
                    else files.Add((FileInfo)entry);
                }
            }
            long bytes=0;
            foreach(var file in files)
            {
                token.ThrowIfCancellationRequested();
                var path=CRS.IO.PhysicalPathGuard.Child(root,Path.GetRelativePath(root,file.FullName));
                var length=file.Length;
                File.Delete(path);
                bytes+=length;
            }
            foreach(var directory in directories.Skip(1).Reverse())directory.Delete();
            return (files.Count,bytes);
        }
    }
    private readonly AsyncLocal<VerifiedContentLease?> stableEvidence=new();
    internal VerifiedContentLease? StableEvidence=>stableEvidence.Value;
    public IDisposable HoldVerifiedEvidence()
    {
        if(stableEvidence.Value is not null)throw new InvalidOperationException("原件稳定租约不能嵌套。");
        var lease=new VerifiedContentLease();stableEvidence.Value=lease;
        return new QueryScope(()=>{stableEvidence.Value=null;lease.Dispose();});
    }
    private readonly int verificationParallelism=8;
    private readonly RawEvidenceReadAdmission verificationReads=new(8);
    private readonly AsyncLocal<bool> queryVerification=new();
    public RawEvidenceReadActivity VerificationActivity=>verificationReads.Activity;
    /// <summary>只读金融快照优先核验；作用域随逻辑查询流动，不缓存原件，不改变知识时间或完整性结论。</summary>
    public IDisposable PrioritizeQueryVerification()
    {var previous=queryVerification.Value;queryVerification.Value=true;return new QueryScope(()=>queryVerification.Value=previous);}
    private sealed class QueryScope(Action restore):IDisposable
    {private Action? current=restore;public void Dispose()=>Interlocked.Exchange(ref current,null)?.Invoke();}
    /// <summary>仅调整有界读取并发，不缓存核验结论；保留原三参数构造签名，供真实只读A/B测量及隔离取消检查。</summary>
    public RawEvidenceStore(string root,Action? beforeWrite,Func<string,Stream>? openRead,int verificationParallelism):this(root,beforeWrite,openRead)
    {
        if(verificationParallelism is <1 or >16)throw new ArgumentOutOfRangeException(nameof(verificationParallelism));
        this.verificationParallelism=verificationParallelism;
        verificationReads=new(verificationParallelism);
    }
    /// <summary>只导出已经复核哈希的字节；先写同目录临时文件，取消或失败不覆盖已有目标。</summary>
    public async Task ExportVerifiedAsync(string hash,string destination,IReadOnlyList<string> protectedDirectories,CancellationToken cancellationToken)
    {
        if(DiscardsPayloads)throw new InvalidDataException("仅保留已解析数据，原件不可导出。");
        if(!ContentFingerprint.IsSha256Hex(hash))throw new InvalidDataException("证据哈希格式无效。");
        var target=Path.GetFullPath(destination);
        foreach(var directory in protectedDirectories)
        {
            var boundary=Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            if(target.StartsWith(boundary,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("不能把导出文件写入插件的数据库、证据、日志或备份目录。");
        }
        // 拒绝重解析目录，避免符号链接将普通导出路径转向插件存储。
        for(var directory=new DirectoryInfo(Path.GetDirectoryName(target)!);directory is not null;directory=directory.Parent)
            if(directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("导出目录不能包含符号链接或重解析点。");
        var bytes=await ReadBoundedAsync(Path.Combine(root,hash+".raw"),OfficialEquityDocuments.MaximumEvidenceBytes(hash),cancellationToken).ConfigureAwait(false);
        if(!ContentFingerprint.Matches(hash,bytes))throw new InvalidDataException("原始证据损坏，拒绝导出为已核验文件。");
        var temporary=target+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            await using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,8192,true))
            {await output.WriteAsync(bytes,cancellationToken).ConfigureAwait(false);output.Flush(true);}
            cancellationToken.ThrowIfCancellationRequested();File.Move(temporary,target,true);
        }
        finally {if(File.Exists(temporary))File.Delete(temporary);}
    }
    public async Task<byte[]> ReadImportFileAsync(string path,CancellationToken cancellationToken)
        =>await ReadBoundedAsync(path,8*1024*1024,cancellationToken).ConfigureAwait(false);
    /// <summary>同一份有界字节核验后交给后台解析，避免先验哈希再打开文件的内容竞态。</summary>
    internal byte[] ReadVerified(string hash,CancellationToken token)
    {
        if(DiscardsPayloads)throw new InvalidDataException("仅保留已解析数据，原件不可复核。");
        if(!ContentFingerprint.IsSha256Hex(hash))throw new InvalidDataException("证据哈希格式无效。");
        using var lease=verificationReads.EnterAsync(queryVerification.Value,token).GetAwaiter().GetResult();
        var bytes=ReadBoundedAsync(Path.Combine(root,hash+".raw"),OfficialEquityDocuments.MaximumEvidenceBytes(hash),token).GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();
        if(!ContentFingerprint.Matches(hash,bytes))throw new InvalidDataException("持有人原件损坏，不能继续解析。");
        return bytes;
    }
    // 普通导入仍限8MiB；只有已绑定摘要的正式原件读验/导出可使用较大上限，不能靠文件名批准任意正文。
    private async Task<byte[]> ReadBoundedAsync(string path,int maximumBytes,CancellationToken cancellationToken)
    {
        await using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,8192,true);
        if(input.Length>maximumBytes)throw new InvalidDataException("原件超过允许的文件大小。");
        using var content=new MemoryStream();var buffer=new byte[8192];int read;
        while((read=await input.ReadAsync(buffer,cancellationToken).ConfigureAwait(false))>0)
        {if(content.Length+read>maximumBytes)throw new InvalidDataException("原件超过允许的文件大小。");await content.WriteAsync(buffer.AsMemory(0,read),cancellationToken).ConfigureAwait(false);}
        return content.ToArray();
    }
    public string Save(byte[] content)=>Save(content,CancellationToken.None);
    public string Save(byte[] content,CancellationToken token)
    {
        if(retentionMarker is null)return SaveCore(content,token);
        lock(retentionGate)return SaveCore(content,token);
    }
    private string SaveCore(byte[] content,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 即便稍后失败或去重，也先通过宿主写入门槛；升级时保守保留候选数据。
        beforeWrite?.Invoke();
        var hash = ContentFingerprint.Sha256(content); var target = Path.Combine(root, hash + ".raw");
        // 大小及身份不符在写临时原件前拒绝，不能留下之后必然无法核验的金融证据。
        if(content.Length>OfficialEquityDocuments.MaximumEvidenceBytes(hash))throw new InvalidDataException("原件超过允许的文件大小。");
        if(DiscardsPayloads)return hash;
        Directory.CreateDirectory(root);
        if (File.Exists(target)) { if (!VerifyAsync(hash,token).GetAwaiter().GetResult()) throw new InvalidDataException("Evidence integrity failure."); return hash; }
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                for(var offset=0;offset<content.Length;offset+=65536){token.ThrowIfCancellationRequested();output.Write(content.AsSpan(offset,Math.Min(65536,content.Length-offset)));}
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            try{File.Move(temporary, target);}
            catch(IOException) when(File.Exists(target))
            {
                // 并行来源可能取得相同原件；只接受另一执行已原子保存且哈希正确的文件。
                if(!VerifyAsync(hash,token).GetAwaiter().GetResult())throw new InvalidDataException("Evidence integrity failure.");
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return hash;
    }
    public bool Verify(string hash)=>VerifyAsync(hash,CancellationToken.None).GetAwaiter().GetResult();
    internal long? DeleteVerifiedPayload(string hash,CancellationToken token)
    {
        if(!ContentFingerprint.IsSha256Hex(hash))throw new InvalidDataException("待清理文件摘要无效。");
        var path=CRS.IO.PhysicalPathGuard.Child(root,hash+".raw");
        if(!File.Exists(path))return null;
        if(!VerifyAsync(hash,token).GetAwaiter().GetResult())throw new InvalidDataException("文件与清理清单的摘要不符。");
        token.ThrowIfCancellationRequested();
        var length=new FileInfo(path).Length;
        File.Delete(path);
        return length;
    }
    private async Task<bool> VerifyAsync(string hash,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(DiscardsPayloads)return false;
        if (!ContentFingerprint.IsSha256Hex(hash)) return false;
        var path = Path.Combine(root, hash + ".raw");
        if(stableEvidence.Value is {} stable)
        {
            using var reading=await verificationReads.EnterAsync(queryVerification.Value,token).ConfigureAwait(false);
            return await stable.VerifyAsync(path,hash,OfficialEquityDocuments.MaximumEvidenceBytes(hash),token,
                openRead is null?null:async cancellation=>
                {
                    // 注入的读取器只作为受控观察点；实际SHA始终读取租约持有的真实文件。
                    await using var observed=openRead(path);await observed.ReadAsync(new byte[1],cancellation).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }
        try
        {
            // 每个批次仍有界并行，同一库的所有批次还共享额度；后台巡检不能把句柄数乘到24并与查询争抢磁盘。
            using var lease=await verificationReads.EnterAsync(queryVerification.Value,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 同一句柄逐块异步读取；取消能中断正在等待的文件读取，而不只在文件之间检查。
            await using var stream=openRead?.Invoke(path)??new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,16384,FileOptions.Asynchronous|FileOptions.SequentialScan);
            var maximumBytes=OfficialEquityDocuments.MaximumEvidenceBytes(hash);
            if(stream.Length>maximumBytes)return false;
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer=new byte[16384];var total=0;
            while(true)
            {
                var read=await stream.ReadAsync(buffer.AsMemory(),token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();if(read==0)break;
                total+=read;if(total>maximumBytes)return false;
                digest.AppendData(buffer,0,read);
            }
            token.ThrowIfCancellationRequested();
            return Convert.ToHexString(digest.GetHashAndReset())==hash;
        }
        catch(FileNotFoundException){return false;}
        catch(DirectoryNotFoundException){return false;}
    }
    /// <summary>仅本次操作共享结果；默认最多八个只读句柄并行，下一次查询仍重新校验全部原件。</summary>
    public IReadOnlyDictionary<string,bool> VerifyMany(IEnumerable<string> hashes,CancellationToken token)
    {
        var results=new System.Collections.Concurrent.ConcurrentDictionary<string,bool>(StringComparer.Ordinal);
        token.ThrowIfCancellationRequested();
        Parallel.ForEachAsync(hashes.Distinct(StringComparer.Ordinal),
            new ParallelOptions{MaxDegreeOfParallelism=verificationParallelism,CancellationToken=token},
            async(hash,cancellation)=>results[hash]=await VerifyAsync(hash,cancellation).ConfigureAwait(false))
            .GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();
        return results;
    }
}
