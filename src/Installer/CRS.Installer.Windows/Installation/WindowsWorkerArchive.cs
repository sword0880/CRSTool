using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Principal;
using System.Text.Json;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using Microsoft.Win32;

namespace CRS.Installer.Windows.Installation;

internal sealed class WindowsWorkerArchive : IDisposable
{
    private const string ManifestName = "release.json";
    private const string PluginIndex = "trusted-background-plugins.json";
    private readonly string stage;
    private readonly WorkerPackageVerifier verifier = new();

    internal WindowsWorkerArchive()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        stage = UpgradeFiles.Child(programFiles, "CRS.WorkerArchive-" + Guid.NewGuid().ToString("N"));
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(stage).Create(acl);
    }

    internal string Package => UpgradeFiles.Child(stage, "package");
    internal string AgentArchive => UpgradeFiles.Child(stage, "plugin.zip");

    internal async Task<PackageVerificationResult> CopyRepairBaselineAsync(PackageVerificationResult installed)
    {
        var copy = UpgradeFiles.Child(stage, "local-baseline");
        Directory.CreateDirectory(copy);
        await new WindowsFirstInstallPlatform().CopyVerifiedPackageAsync(installed, copy, CancellationToken.None);
        var verified = await verifier.VerifyAsync(copy, installed.ManifestSha256);
        if (!verified.IsValid || verified.Manifest is not { Development: false })
            throw new InvalidDataException("Local repair baseline changed during copying.");
        return verified;
    }

    internal async Task<PackageVerificationResult> DownloadRepairBaselineAsync(string version, string digest)
    {
        using var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CRS-Worker-Installer/1.0");
        return await WorkerRepairPackageSource.DownloadAsync(client, version, digest, stage);
    }

    internal async Task<PackageVerificationResult> DownloadAdministratorConfirmedBaselineAsync(string version)
    {
        using var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CRS-Worker-Installer/1.0");
        return await WorkerRepairPackageSource.DownloadAdministratorConfirmedAsync(client, version, stage);
    }

    internal static string ReadPublisher()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var policy = machine.OpenSubKey(@"SOFTWARE\CRS\WorkerUpdates");
        if (policy?.GetValue("PublisherThumbprint") is not string { Length: 40 } publisher || !publisher.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("未配置受信的 Worker 发布者。");
        return publisher;
    }

    internal static void VerifyPublisher(PackageVerificationResult package, string publisher)
    {
        var bytes = File.ReadAllBytes(UpgradeFiles.Child(package.PackageDirectory, ManifestName));
        if (!UpgradeFiles.Equal(Convert.ToHexString(SHA256.HashData(bytes)), package.ManifestSha256))
            throw new InvalidDataException("发行清单在签名验证前发生变化。");
        var signature = UpgradeFiles.Child(package.PackageDirectory, ManifestName + ".p7s");
        if (new FileInfo(signature).Length is <= 0 or > 128 * 1024)
            throw new InvalidDataException("Worker 发行签名大小无效。");
        var cms = new SignedCms(new ContentInfo(bytes), detached: true);
        cms.Decode(File.ReadAllBytes(signature));
        if (cms.SignerInfos.Count != 1 ||
            !string.Equals(cms.SignerInfos[0].Certificate?.Thumbprint, publisher, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Worker 发行签名与机器配置的发布者不匹配。");
        cms.CheckSignature(verifySignatureOnly: false);
    }

    internal async Task<PackageVerificationResult> PrepareAsync(string archive, string sha256,
        string? pluginId, string active, string data, int? protocol = null, CancellationToken token = default)
    {
        var source = pluginId is null ? Package : UpgradeFiles.Child(stage, "delta");
        await WorkerArchive.ExtractAsync(archive, sha256, source, token);
        var bundle = pluginId is not null && File.Exists(UpgradeFiles.Child(source, WorkerPluginBundle.Metadata));
        if (protocol.HasValue && protocol != (bundle ? 2 : 1))
            throw new InvalidDataException("插件包与代理请求协议不一致。");
        if (bundle)
        {
            var confirmed = InstallationRepairCoordinator.ConfirmedRelease(
                await new JsonInstallationJournal(data).ReadAsync(token),
                await new WorkerUpgradeJournalStore(data).ReadAsync(token))
                ?? throw new InvalidDataException("缺少已确认的 Worker 发行记录。");
            var installed = await verifier.VerifyAsync(active, confirmed.Digest, token);
            return await WorkerPluginBundle.MaterializeAsync(installed, source, pluginId!, Package, token);
        }
        var manifest = UpgradeFiles.Child(source, ManifestName);
        if (new FileInfo(manifest).Length is <= 0 or > 2 * 1024 * 1024)
            throw new InvalidDataException("Worker 发行清单大小无效。");
        var digest = UpgradeFiles.Hash(manifest);
        if (pluginId is not null)
            MaterializePlugin(source, active, pluginId);
        var candidate = await verifier.VerifyAsync(Package, digest);
        if (!candidate.IsValid || candidate.Manifest is not { Development: false })
            throw new InvalidDataException("正式 Worker 发行校验失败。 " + string.Join(" ", candidate.Errors));
        if (pluginId is not null)
        {
            var previous = await verifier.VerifyAsync(active, UpgradeFiles.Hash(UpgradeFiles.Child(active, ManifestName)));
            if (!previous.IsValid || previous.Manifest is not { Development: false })
                throw new InvalidDataException("已安装的 Worker 发行文件校验失败。");
            ReleaseUpgradePolicy.Check(previous, candidate, pluginId);
        }
        return candidate;
    }

    private void MaterializePlugin(string delta, string active, string pluginId)
    {
        using var release = JsonDocument.Parse(File.ReadAllBytes(UpgradeFiles.Child(delta, ManifestName)));
        var index = UpgradeFiles.Child(delta, PluginIndex);
        if (new FileInfo(index).Length is <= 0 or > 2 * 1024 * 1024)
            throw new InvalidDataException("插件信任索引大小无效。");
        using var plugins = JsonDocument.Parse(File.ReadAllBytes(index));
        var entry = plugins.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == pluginId);
        var version = entry.GetProperty("version").GetString();
        if (!Version.TryParse(version, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 ||
            version != parsed.ToString(3))
            throw new InvalidDataException("插件版本格式无效。");
        var prefix = $"Plugins/{pluginId}/{version}/";
        var inventory = release.RootElement.GetProperty("files").EnumerateObject().Select(x => x.Name).ToArray();
        var allowed = inventory.Where(x => x.StartsWith(prefix, StringComparison.Ordinal))
            .Append(ManifestName).Append(PluginIndex).ToHashSet(StringComparer.Ordinal);
        if (!allowed.SetEquals(UpgradeFiles.Inventory(delta, live: false).Keys))
            throw new InvalidDataException("插件增量包文件与插件清单不符。");
        Directory.CreateDirectory(Package);
        foreach (var relative in inventory.Append(ManifestName))
        {
            var origin = allowed.Contains(relative) ? delta : active;
            var target = UpgradeFiles.Child(Package, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(UpgradeFiles.Child(origin, relative), target);
        }
    }

    public void Dispose()
    {
        try
        {
            _ = UpgradeFiles.Inventory(stage, live: false);
            Directory.Delete(stage, recursive: true);
        }
        catch (IOException) { Console.Error.WriteLine("无法清理 Worker 私有暂存目录。"); }
        catch (InvalidDataException) { Console.Error.WriteLine("Unverified repair archive staging left for diagnosis."); }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine("无法清理 Worker 私有暂存目录。"); }
    }
}
