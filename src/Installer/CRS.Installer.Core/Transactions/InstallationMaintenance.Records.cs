using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Core.Transactions;

public sealed partial class InstallationMaintenance
{
    // 仅由本轮已验证的终态、回执及回收账本填充，不从目录年龄推断版本已经过期。
    private readonly Dictionary<string,string> settled = new(StringComparer.Ordinal);
    private readonly HashSet<string> vacant = new(StringComparer.Ordinal);
    private readonly Action<string,bool>? inspectMetadata;

    private bool VacantTransaction(string id,string scope)
    {
        if (Directory.EnumerateFileSystemEntries(scope).Any() ||
            InstallationStateDetector.PathExists(Child(quarantine,id))) return false;
        var path = Child(ledger,id+".json");
        if (File.Exists(path))
        {
            var ticket = Read<Ticket>(path);
            if (ticket.Id!=id || ticket.State!="Purged") return false;
        }
        else if (now-Directory.GetLastWriteTimeUtc(scope)<Grace) return false;
        vacant.Add(id);
        return true;
    }

    // 双文件回执先删 payload，最后删除独立终态。中断后仍有终态摘要和已完成账本可核验。
    private bool ResumeDesktopRecord(string id,string scope,string proof,InstallationJournalEntry journal)
    {
        var path = Child(ledger,id+".json");
        if (!File.Exists(path) || !InstalledDesktopVersions.TryParseVersion(journal.CandidateVersion,out _) ||
            InstallationStateDetector.PathExists(Child(root,journal.CandidateVersion)) ||
            InstallationStateDetector.PathExists(Child(scope,"staged")) ||
            InstallationStateDetector.PathExists(Child(quarantine,id))) return false;
        var ticket = Read<Ticket>(path);
        if (ticket.Format!=1 || ticket.Id!=id || ticket.State!="Purged" || !Equal(ticket.Proof,Hash(proof)))
            return false;
        settled[id]=ticket.Proof;
        return true;
    }

    private void CleanupMetadata(string active,bool canRetire,string? firstInstall=null)
    {
        bool desktop = Path.GetFileName(root)=="Desktop";
        var parent = Path.GetDirectoryName(transactions)!;
        var product = Path.GetFileName(root);
        void Attempt(string label,Action operation)
        {
            token.ThrowIfCancellationRequested();
            try { operation(); }
            catch (Exception e) when (Expected(e))
            {
                items.Add(new(label,e is IOException ? "Blocked" : "Review","维护文件被占用或身份、权限无法核验"));
            }
        }
        void Note(string label,string reason,long bytes=0) =>
            items.Add(new(label,execute ? "Cleaned" : "EligibleMetadata",reason,bytes));
        void Empty(string directory,string label)
        {
            if (!Directory.Exists(directory)) return;
            RejectLinks(directory);
            if (Directory.EnumerateFileSystemEntries(directory).Any()) return;
            inspectMetadata?.Invoke(directory,true);
            if (execute) Directory.Delete(directory,false);
            Note(label,"空维护目录");
        }
        void Temps(string directory,string prefix,string extension)
        {
            if (!Directory.Exists(directory)) return;
            RejectLinks(directory);
            foreach (var path in Directory.EnumerateFiles(directory,prefix+".*."+extension).ToArray())
            {
                var name=Path.GetFileName(path);
                if (name.Length!=prefix.Length+34+extension.Length ||
                    !Guid.TryParseExact(name.AsSpan(prefix.Length+1,32),"N",out var guid) || guid==Guid.Empty ||
                    name!=$"{prefix}.{guid:N}.{extension}") continue;
                Attempt(name,()=>
                {
                    var file=Child(directory,name);
                    if (now-File.GetLastWriteTimeUtc(file)<Grace) return;
                    if (new FileInfo(file).Length!=0)
                    {
                        items.Add(new(name,"Review","临时文件有内容，保留待核查"));
                        return;
                    }
                    CheckMetadataFile(file);
                    if (new FileInfo(file).Length!=0 || now-File.GetLastWriteTimeUtc(file)<Grace)
                        throw new InvalidDataException();
                    if (execute) File.Delete(file);
                    Note(name,"已过 24 小时的空安装临时文件");
                });
            }
        }
        if (desktop)
        {
            var manager=Child(root,"maintenance");
            Attempt("desktop-installation.json.tmp",()=>Temps(manager,"desktop-installation.json","tmp"));
            Attempt("CRS.Desktop.Installer.exe.tmp",()=>Temps(manager,"CRS.Desktop.Installer.exe","tmp"));
        }
        Attempt(product+"-maintenance.json.new",()=>Temps(parent,product+"-maintenance.json","new"));
        foreach (var (id,scope) in Transactions().ToArray())
        {
            if (id==active || id==firstInstall) continue;
            var label=product+"/"+id;
            Attempt(label,()=>
            {
                if (desktop && File.Exists(Child(scope,"payload.json"))) Temps(scope,"payload.json","tmp");
                if (desktop) Temps(scope,"startup.json","tmp");
                if (File.Exists(Child(scope,"terminal.json"))) Temps(scope,"terminal.json","tmp");
                if (!canRetire) return;
                if (vacant.Contains(id)) { Empty(scope,label); return; }
                if (!settled.TryGetValue(id,out var digest) || InstallationStateDetector.PathExists(Child(quarantine,id))) return;
                var entries=Directory.EnumerateFileSystemEntries(scope).ToArray();
                if (entries.Any(f=>Directory.Exists(f) ||
                    (Path.GetFileName(f)!="terminal.json" && (!desktop || Path.GetFileName(f) is not ("payload.json" or "startup.json")))))
                {
                    items.Add(new(label,"Review","事务中还有其他文件，保留回执"));
                    return;
                }
                var terminal=Child(scope,"terminal.json");
                var payload=Child(scope,"payload.json");
                var startup=Child(scope,"startup.json");
                if (desktop && File.Exists(startup) && (!File.Exists(terminal) ||
                    !HasDesktopStartup(Read<DesktopProof>(terminal,32768).Journal,digest)))
                    throw new InvalidDataException();
                var proof=File.Exists(terminal) ? terminal : payload;
                if (!File.Exists(proof) || !Equal(Hash(proof),digest)) throw new InvalidDataException();
                if (desktop && File.Exists(terminal) && File.Exists(payload) &&
                    !Equal(Hash(payload),Read<DesktopProof>(terminal,32768).ReceiptHash)) throw new InvalidDataException();
                inspectMetadata?.Invoke(scope,true);
                foreach (var file in entries) CheckMetadataFile(file);
                var bytes=entries.Sum(f=>new FileInfo(f).Length);
                if (execute)
                {
                    if (desktop && File.Exists(startup)) File.Delete(startup);
                    if (desktop && File.Exists(payload))
                    {
                        File.Delete(payload);
                        checkpoint?.Invoke("ReceiptDeleted");
                    }
                    if (File.Exists(terminal)) File.Delete(terminal);
                    Directory.Delete(scope,false);
                }
                Note(label,"已结案的安装回执和事务目录",bytes);
            });
        }
        Attempt("Quarantine/"+product,()=>Empty(quarantine,"Quarantine/"+product));
        if (!desktop) Attempt("WorkerInstaller",()=>Empty(Child(parent,"WorkerInstaller"),"WorkerInstaller"));
    }

    private void CheckMetadataFile(string path)
    {
        RejectLinks(path);
        inspectMetadata?.Invoke(path,false);
        using var exclusive=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.None);
    }
}
