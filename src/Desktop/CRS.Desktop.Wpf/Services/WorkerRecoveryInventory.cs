using System.IO;
using System.Text.Json;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Transactions;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.DesktopClient.Services;

// 只交叉核对清单和事务引用。不能据此判定全部载荷完整，更不能授权删除。
internal static class WorkerRecoveryInventory
{
    private static bool Matches(string root,string name,string? digest)
    {
        if(digest is not {Length:64} || !digest.All(Uri.IsHexDigit))return false;
        var path=Child(root,name);
        var size=new FileInfo(path).Length;
        return size is >0 and <=8388608 && Equal(Hash(path),digest);
    }

    internal static async Task<string> CheckAsync(string program,string data,
        IReadOnlyList<InstallationDirectoryTransaction> transactions,CancellationToken token)
    {
        var store=new WorkerUpgradeJournalStore(data);
        var current=await store.ReadAsync(token).ConfigureAwait(false);
        var maintenance=Child(data,"maintenance");
        int missing=0,failed=0,review=0;
        foreach(var entry in transactions.Where(t=>t.Product=="Worker"))
        {
            token.ThrowIfCancellationRequested();
            if(entry.TransactionId==current?.Id)continue;
            if(!Guid.TryParseExact(entry.TransactionId,"N",out _)){missing++;continue;}
            try
            {
                var old=SetupRecoveryReferences.Read<WorkerUpgradeRecord>(Child(maintenance,entry.TransactionId+".json"));
                if(old.Id!=entry.TransactionId || old.Format!=1)missing++;
                else if(old.Stage=="RolledBack" && entry.Entries.Any(x=>x.Name=="failed"))failed++;
                else review++;
            }
            catch(Exception error) when(SetupRetention.Unavailable(error)) {missing++;}
        }
        var status="当前恢复清单未核实，保留全部相关资料";
        if(current is {Stage:"Committed",ProgramLayout:1})
        {
            try
            {
                var previous=current.PreviousReleaseHash;
                var active=current.CandidateReleaseHash;
                var scope=Child(program,"Maintenance/Background/"+current.Id);
                if(SetupRecoveryReferences.Read<WorkerUpgradeRecord>(Child(scope,"terminal.json"))==current &&
                    Matches(program,"Background/release.json",active) &&
                    Matches(scope,"previous/release.json",previous) &&
                    Matches(maintenance,current.Id+"/snapshot.json",current.BackupManifestHash) &&
                    Matches(program,"WorkerRecovery/"+active+"/release.json",active) &&
                    Matches(program,"WorkerRecovery/"+previous+"/release.json",previous) &&
                    await store.ReadAsync(token).ConfigureAwait(false)==current)
                    status="当前程序、上代程序、数据快照与两代恢复缓存的清单引用一致";
            }
            catch(Exception error) when(SetupRetention.Unavailable(error)) { }
        }
        return $"后台恢复核对：{status}。归档缺失或异常 {missing} 项，回滚失败载荷 {failed} 项，其他旧事务 {review} 项，均保留。";
    }
}
