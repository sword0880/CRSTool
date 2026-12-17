using System.Text.Json;
using CRS.Maintenance;
using Microsoft.Data.Sqlite;

namespace CRS.Worker.Service;

public sealed partial class WorkerDataCleanup
{
    private const string IncompleteBackupCategory="IncompleteUpgradeBackup";
    private const string NationalTeamRawPrefix="snapshot/plugins/crs.national-team/raw/";

    private void AddIncompleteSnapshots(
        List<(DataCleanupEntry Entry,string Directory,string Archive)> candidates,
        Target? retained,List<DataCleanupEntry> entries,List<Target> targets,CancellationToken token,Operation operation)
    {
        foreach(var candidate in candidates)
        {
            var entry=candidate.Entry with{Category=IncompleteBackupCategory,Reason="新回退点尚未验证，保留残缺快照。"};
            try
            {
                if(retained is null){operation.UnverifiedBackups++;entries.Add(entry);continue;}
                var children=new DirectoryInfo(candidate.Directory).EnumerateFileSystemInfos().ToArray();
                if(children.Length!=1||children[0] is not DirectoryInfo||children[0].Name!="snapshot")
                    throw new InvalidDataException("残缺快照含其他维护资料。");
                var files=Files(candidate.Directory,token,operation);
                var expected=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                var canReadRaw=files.Any(file=>NationalTeamRawHash(Relative(candidate.Directory,file.FullName)) is not null)
                    &&ReadRequiredNationalTeamEvidence(token) is not null;
                long bytes=0;
                foreach(var file in files)
                {
                    var relative=Relative(candidate.Directory,file.FullName);
                    var rawHash=NationalTeamRawHash(relative);
                    var knownHash=rawHash is null?retained.ExpectedHashes!.GetValueOrDefault(relative):canReadRaw?rawHash:null;
                    if(knownHash is null||!Hash(file.FullName,token,operation).Equals(knownHash,StringComparison.OrdinalIgnoreCase))continue;
                    expected.Add(relative,knownHash);bytes=checked(bytes+file.Length);
                }
                var remaining=files.Count-expected.Count;
                var eligible=expected.Count!=0||remaining==0;
                entry=entry with{Name="回滚后的不完整快照 "+entry.Id[..8],Bytes=bytes,Files=expected.Count,Eligible=eligible,Selected=eligible&&operation.Options.IncludeHistoricalBackups,
                    Reason=remaining>0?$"回滚残留可按摘要清理，另有 {remaining} 个未获证明的文件保留。":
                        "可清理已回滚的残缺快照；清理前恢复当前仍引用的原件。"};
                if(entry.Selected)targets.Add(new(entry,candidate.Directory,Hash(candidate.Archive,token,operation),null,expected));
            }
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException)
            {entry=entry with{Reason="残缺快照的目录或历史记录无法核实，保留。"};operation.UnverifiedBackups++;}
            entries.Add(entry);
        }
    }

    private void ExecuteIncompleteSnapshot(Operation operation,Target target,WorkerUpgradeRecord current,CancellationToken token)
    {
        var id=target.Entry.Id;
        if(current.Stage!="Committed"||current.Id==id||!operation.Retained.Any(x=>x.Entry.Id==current.Id)||
            target.FullPath!=Child("maintenance/"+id))
            throw new InvalidDataException("缺少经过验证的新回退点。");
        var archive=Child("maintenance/"+id+".json");
        var old=ReadRecord(archive);
        if(Hash(archive,token,operation)!=target.ArchiveHash||old.Id!=id||old.Stage!="RolledBack"||
            old.BackupManifestHash is not null||old.UpdatedUtc>=current.UpdatedUtc)
            throw new InvalidDataException("旧回滚记录发生变化。");
        var files=Files(target.FullPath,token,operation,countFiles:false);
        var expected=target.ExpectedHashes!;
        var required=expected.Keys.Any(x=>NationalTeamRawHash(x) is not null)?ReadRequiredNationalTeamEvidence(token):null;
        Phase(operation,"Deleting","正在恢复仍被引用的原件，并清理已核验的旧回滚文件。");
        foreach(var file in files.Where(x=>expected.ContainsKey(Relative(target.FullPath,x.FullName))))
        {
            token.ThrowIfCancellationRequested();StorageSecurity.RejectLinks(file.FullName);
            var relative=Relative(target.FullPath,file.FullName);
            var hash=expected[relative];
            if(!Hash(file.FullName,token,operation).Equals(hash,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("残缺快照字节发生变化。");
            if(NationalTeamRawHash(relative) is {} rawHash)
            {
                if(required is null)throw new InvalidDataException("当前原件引用清单不可用。");
                if(required.Contains(rawHash)&&RestoreRequiredEvidence(file.FullName,rawHash,token,operation))operation.RecoveredEvidence++;
            }
            var bytes=file.Length;File.Delete(file.FullName);Deleted(operation,bytes);
        }
        if(Files(target.FullPath,token,operation,countFiles:false).Count==0)
            RemoveEmptyDirectories(target.FullPath,token,operation);
    }

    private static string Relative(string directory,string file)=>Path.GetRelativePath(directory,file).Replace('\\','/');

    private static string? NationalTeamRawHash(string relative)
    {
        if(!relative.StartsWith(NationalTeamRawPrefix,StringComparison.OrdinalIgnoreCase)||
            !relative.EndsWith(".raw",StringComparison.OrdinalIgnoreCase)||relative.Length!=NationalTeamRawPrefix.Length+68)
            return null;
        var hash=relative.Substring(NationalTeamRawPrefix.Length,64);
        return hash.All(char.IsAsciiHexDigit)?hash.ToUpperInvariant():null;
    }

    private HashSet<string>? ReadRequiredNationalTeamEvidence(CancellationToken token)
    {
        if(NationalTeamOriginalsDisabled())return new(StringComparer.OrdinalIgnoreCase);
        var path=Child("plugins/crs.national-team/data/market.db");
        if(!File.Exists(path))return null;
        try
        {
            SQLitePCL.Batteries_V2.Init();
            using var database=new SqliteConnection(new SqliteConnectionStringBuilder
                {DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=2}.ToString());
            database.Open();
            using var command=database.CreateCommand();
            command.CommandText="SELECT hash FROM worker_retained_raw_hash_v1 WHERE hash IS NOT NULL";
            using var reader=command.ExecuteReader();
            var hashes=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while(reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var hash=reader.GetString(0);
                if(hash.Length!=64||!hash.All(char.IsAsciiHexDigit)||hashes.Count>=MaximumFiles)return null;
                hashes.Add(hash);
            }
            return hashes;
        }
        catch(SqliteException){return null;}
    }

    private bool RestoreRequiredEvidence(string source,string hash,CancellationToken token,Operation operation)
    {
        if(NationalTeamOriginalsDisabled())return false;
        var destination=Child("plugins/crs.national-team/raw/"+hash+".raw");
        if(File.Exists(destination))
        {
            if(Hash(destination,token,operation)!=hash)
                throw new InvalidDataException("活动原件已存在但摘要不符，保留旧副本。");
            return false;
        }
        var temporary=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source,temporary);
            if(Hash(temporary,token,operation)!=hash)throw new InvalidDataException("恢复原件的摘要不符。");
            if(NationalTeamOriginalsDisabled())return false;
            try{File.Move(temporary,destination);}
            catch(IOException) when(File.Exists(destination)&&Hash(destination,token,operation)==hash){return false;}
            if(NationalTeamOriginalsDisabled()){File.Delete(destination);return false;}
            return true;
        }
        finally {File.Delete(temporary);}
    }
    private bool NationalTeamOriginalsDisabled()
        =>File.Exists(Child("plugins/crs.national-team/"+NationalTeamRawRetention.DisabledMarker));
}
