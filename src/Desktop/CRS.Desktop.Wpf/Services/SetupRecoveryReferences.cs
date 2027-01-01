using System.IO;
using System.Text.Json;
using CRS.Installer.Core.Transactions;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.DesktopClient.Services;

// Desktop 安装包不与 Worker 的数据副本互换。只认同一安装产品的规范版本、启动回执和安装器终态。
internal sealed class SetupRecoveryReferences(string home,string desktop)
{
    private sealed record Terminal(int Format,InstallationJournalEntry Journal,string ReceiptHash);
    private sealed record Payload(int Format,Guid TransactionId,string Version,string ArchiveSha256);
    private sealed record Result(string State);
    private static void Require(bool valid)
    {
        if(!valid)throw new InvalidDataException("恢复链不完整或仍有维护任务。");
    }

    internal static T Read<T>(string path,int limit=32768) where T:class
    {
        RejectLinks(path);
        using var stream=File.OpenRead(path);
        Require(stream.Length>0 && stream.Length<=limit);
        return JsonSerializer.Deserialize<T>(stream)??throw new InvalidDataException();
    }

    private static IEnumerable<string> Directories(string path)
    {
        RejectLinks(path);
        string[] folders;
        try { folders=Directory.EnumerateDirectories(path).Take(1025).ToArray(); }
        catch(DirectoryNotFoundException){return [];}
        Require(folders.Length<=1024);
        foreach(var folder in folders)RejectLinks(folder);
        return folders;
    }

    private static Version Parse(string value) =>
        InstalledDesktopVersions.TryParseVersion(value,out var version) ? version! : throw new InvalidDataException();

    internal bool Allows(Version candidate,int keep)
    {
        if(keep is <2 or >10)throw new ArgumentOutOfRangeException(nameof(keep));
        var install=new JsonInstallationJournal(desktop,"desktop-installation.json").ReadAsync(default).GetAwaiter().GetResult();
        if(install is not {Product:"CRS.Desktop.Wpf",Stage:InstallationStage.Committed})return false;
        var active=Parse(install.CandidateVersion);
        var versions=Directories(desktop).Select(Path.GetFileName).OfType<string>()
            .Where(v=>InstalledDesktopVersions.TryParseVersion(v,out _)).Select(Parse).OrderDescending().ToArray();
        if(versions.Length<keep || active!=versions[0] || candidate>=versions[keep-1] || versions.Contains(candidate))return false;
        if(Directories(home).Any(d=>Path.GetFileName(d)==candidate.ToString()))return false;
        foreach(var dir in new[]{Child(home,".download-leases"),Child(desktop,"maintenance/repair-leases")})
        {
            try { if(Directory.EnumerateFileSystemEntries(dir).Any())return false; }
            catch(DirectoryNotFoundException) { }
        }
        // 发生默认入口回退时保留整条链，直到安装器重新提交并解除回退记录。
        try { _=File.GetAttributes(Child(desktop,"maintenance/desktop-default.json"));return false; }
        catch(FileNotFoundException) { }
        var seen=false;
        foreach(var scope in Directories(Child(Path.GetDirectoryName(desktop)!,"Maintenance/Desktop")))
        {
            var proof=Read<Terminal>(Child(scope,"terminal.json"));
            var j=proof.Journal??throw new InvalidDataException();
            Require(proof.Format==1 && j.SchemaVersion==1 && j.Product=="CRS.Desktop.Wpf" &&
                j.TransactionId.ToString("N")==Path.GetFileName(scope) && j.UpdatedAt<=install.UpdatedAt &&
                j.Stage is InstallationStage.Committed or InstallationStage.RolledBack);
            var file=Child(scope,"payload.json");
            var payload=Read<Payload>(file,8*1024*1024);
            Require(payload.Format==1 && payload.TransactionId==j.TransactionId && payload.Version==j.CandidateVersion &&
                payload.ArchiveSha256==j.CandidateManifestSha256 && Equal(Hash(file),proof.ReceiptHash));
            if(j==install)seen=true;
            if(candidate==Parse(j.CandidateVersion) || (!string.IsNullOrEmpty(j.PreviousVersion) && candidate==Parse(j.PreviousVersion)))return false;
        }
        Require(seen);
        foreach(var scope in Directories(Child(home,"maintenance/startup")))
        {
            var attempt=Read<DesktopStartupConfirmation.Attempt>(Child(scope,"request.json"));
            Require(attempt.Id.ToString("N")==Path.GetFileName(scope) &&
                Read<Result>(Child(scope,"result.json")).State=="Ready");
            if(candidate==Parse(attempt.Version))return false;
            foreach(var exe in new[]{attempt.Previous,attempt.Target})
            {
                Require(Path.IsPathFullyQualified(exe) && Path.GetFileName(exe)==DesktopRelease.Executable);
                if(candidate==Parse(Path.GetFileName(Path.GetDirectoryName(exe))!))return false;
            }
        }
        return true;
    }
}
