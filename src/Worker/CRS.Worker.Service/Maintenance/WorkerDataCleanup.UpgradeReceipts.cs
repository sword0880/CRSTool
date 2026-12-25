using CRS.Maintenance;

namespace CRS.Worker.Service;

public sealed partial class WorkerDataCleanup
{
    private static bool SnapshotServiceLog(string relative)
    {
        const string prefix="snapshot/logs/service-";
        return relative.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)&&relative.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase)&&
            relative.Length==prefix.Length+14&&DateOnly.TryParseExact(relative.AsSpan(prefix.Length,8),"yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _);
    }

    private void AddDetachedUpgradeReceipts(List<DataCleanupEntry> entries,List<Target> targets,WorkerUpgradeRecord current,
        CancellationToken token,Operation operation)
    {
        var maintenance=Child("maintenance");
        if(!Directory.Exists(maintenance))return;
        var cutoff=Now.AddDays(-operation.Options.LogRetentionDays);
        foreach(var file in new DirectoryInfo(maintenance).EnumerateFiles("*.json"))
        {
            token.ThrowIfCancellationRequested();
            var id=Path.GetFileNameWithoutExtension(file.Name);
            if(!Guid.TryParseExact(id,"N",out _)||id==current.Id||file.LastWriteTimeUtc>=cutoff.UtcDateTime||HasUpgradeReferences(id))continue;
            try
            {
                StorageSecurity.RejectLinks(file.FullName);
                var record=ReadRecord(file.FullName);
                if(record.Id!=id||record.UpdatedUtc>=cutoff)continue;
                var entry=new DataCleanupEntry(id,"DetachedUpgradeReceipt","已脱离副本的过期升级回执 "+id[..8],
                    Path.GetRelativePath(root,file.FullName),file.Length,1,true,operation.Options.IncludeHistoricalBackups,"回执已过保留期，关联快照与清理残留均已移除。");
                if(entry.Selected)targets.Add(new(entry,file.FullName,Hash(file.FullName,token,operation),null,null,file.Length));
                entries.Add(entry);
            }
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException){}
        }
    }

    private bool HasUpgradeReferences(string id)
    {
        if(Directory.Exists(Child("maintenance/"+id)))return true;
        if (OperatingSystem.IsWindows())
        {
            // 资料快照释放后，安装管理器可能仍须用此回执核验上代程序或隔离载荷。
            var parent = Path.GetDirectoryName(desktopInstallRoot)!;
            foreach (var relative in new[] { "Maintenance/Background/" + id, "Maintenance/Quarantine/Background/" + id,
                "Background.previous-" + id, "Background.failed-" + id, "Background.stage-" + id })
            {
                try { _ = File.GetAttributes(Path.Combine(parent, relative)); return true; }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
            }
        }
        var trash=Child("maintenance/cleanup-trash");
        return Directory.Exists(trash)&&Directory.EnumerateDirectories(trash).Any(x=>Path.GetFileName(x).EndsWith("-"+id,StringComparison.OrdinalIgnoreCase));
    }

    private void DeleteDetachedUpgradeReceipt(Target target,WorkerUpgradeRecord current,CancellationToken token,Operation operation)
    {
        var id=target.Entry.Id;
        if(id==current.Id||HasUpgradeReferences(id)||Hash(target.FullPath,token,operation)!=target.ArchiveHash)
            throw new InvalidDataException("升级回执重新被引用或内容已改变，保留。");
        File.Delete(target.FullPath);
        Deleted(operation,target.Length);
    }
}
