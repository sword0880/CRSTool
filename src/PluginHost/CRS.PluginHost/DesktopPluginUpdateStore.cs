using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;

namespace CRS.PluginHost;

public sealed record DesktopPluginChannel(string Id, string Name, string TagPrefix, string AssetName, int Schema, string EntryAssembly)
{
    public static DesktopPluginChannel Xueqiu { get; } = From("crs.xueqiu-watch");
    public static DesktopPluginChannel NationalTeam { get; } = From("crs.national-team");

    // The shared registry owns plugin identity; this record only adds the Desktop view of it.
    public static DesktopPluginChannel From(string id) => CRS.Update.Core.PluginRegistry.Get(id) is
        { Desktop: { } desktop } plugin
            ? new(plugin.Id, plugin.DisplayName, plugin.TagPrefix, plugin.Channel, desktop.Schema, desktop.EntryAssembly)
            : throw new InvalidDataException("插件没有桌面端发行通道：" + id);
}

/// <summary>Safe, read-only projection of the latest durable transaction for the management UI.</summary>
public sealed record DesktopPluginTransactionStatus(string PreviousVersion, string CandidateVersion,
    InstallationStage Stage, DateTimeOffset UpdatedAt);

/// <summary>Repository-controlled revocation feed. Entries are bound to an exact plugin version and plugin.json manifest SHA-256.</summary>
public sealed record DesktopPluginRevocationEntry(string PluginId, string Version, string Tag, string ManifestSha256,
    string Reason, DateTimeOffset RevokedAt);
public sealed record DesktopPluginRevocationDocument(int SchemaVersion, DateTimeOffset UpdatedAt,
    IReadOnlyList<DesktopPluginRevocationEntry> Revocations)
{
    public void Validate()
    {
        if (SchemaVersion != 1 || UpdatedAt == default || Revocations is null || Revocations.Count > 10000)
            throw new InvalidDataException("桌面插件撤销清单版本、更新时间或条目数量无效。");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Revocations)
        {
            if (entry is null) throw new InvalidDataException("桌面插件撤销清单包含空记录。");
            var plugin = CRS.Update.Core.PluginRegistry.Find(entry.PluginId);
            if (plugin?.Desktop is null || string.IsNullOrWhiteSpace(entry.Tag) ||
                !Version.TryParse(entry.Version, out var version) || version.Build < 0 || version.Revision >= 0 ||
                version.ToString(3) != entry.Version ||
                !entry.Tag.StartsWith(plugin.TagPrefix, StringComparison.Ordinal) ||
                entry.Tag != plugin.Tag(entry.Version) ||
                !CRS.Common.Integrity.ContentFingerprint.IsSha256Hex(entry.ManifestSha256) ||
                string.IsNullOrWhiteSpace(entry.Reason) || entry.Reason.Length > 500 ||
                entry.RevokedAt == default ||
                !keys.Add(entry.PluginId + "|" + entry.Version + "|" + entry.ManifestSha256.ToLowerInvariant()))
                throw new InvalidDataException("桌面插件撤销清单包含无效或重复记录。");
        }
    }
}

/// <summary>Owns per-user code selection for a desktop plugin and a specific WPF build.</summary>
public sealed class DesktopPluginUpdateStore(string storageRoot, Version hostVersion, Guid hostBuild, int workerProtocol, DesktopPluginChannel channel)
{
    private readonly string root = PackageVerifier.Resolve(storageRoot, $"desktop-updates/{hostVersion.ToString(3)}/{hostBuild:N}");
    private readonly JsonInstallationJournal transactionJournal =
        new(PackageVerifier.Resolve(storageRoot, $"desktop-updates/{hostVersion.ToString(3)}/{hostBuild:N}"), $"plugin-{channel.Id}.json");
    private readonly InstallerLog transactionLog =
        new(Path.Combine(PackageVerifier.Resolve(storageRoot, $"desktop-updates/{hostVersion.ToString(3)}/{hostBuild:N}"), "maintenance", "plugin-updates.jsonl"));
    private readonly string transactionProduct = "CRS.Plugin." + channel.Id;
    private string RevocationPath => PackageVerifier.Resolve(storageRoot, "desktop-updates/revocations.json");
    public DesktopPluginChannel Channel => channel;
    private string SelectionName => channel == DesktopPluginChannel.Xueqiu ? "selection" : channel.Id;
    private bool selectedThisProcess;
    private bool restartRequired;
    private TrustedPackage? selected;

    private sealed record Selection(TrustedPackage? Active = null, TrustedPackage? Previous = null,
        TrustedPackage? Pending = null, TrustedPackage? Starting = null, string? Rejected = null);

    public string? PendingVersion => Read().Pending is { } package ? VersionName(package) : null;
    public bool PendingSupportsHotSwap
    {
        get
        {
            if (restartRequired || Read().Pending is not { } package) return false;
            var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(PackageVerifier.Resolve(PackageVerifier.Resolve(root, package.Directory), "plugin.json")), PackageVerifier.Json);
            return manifest?.HotSwapMode == "side-by-side-v1";
        }
    }
    internal TrustedPackage? PendingForHotSwap() => restartRequired ? null : Read().Pending;
    // A candidate's private assemblies are intentionally isolated in a new AssemblyLoadContext.
    // Package hashes and host-owned shared binaries are still verified by Verify(..., false).
    internal PluginManifest VerifyPendingForHotSwap(TrustedPackage package) => Verify(root, package, activating: false);
    internal void BeginHotSwap(TrustedPackage package)
    {
        using var fileLock = AcquireSelectionLock();
        var state = Read();
        if (restartRequired || state.Starting is not null || state.Pending?.Directory != package.Directory ||
            ReadTransaction() is not { Stage: InstallationStage.Staged })
            throw new InvalidOperationException("插件候选事务已变化，不能热切换。");
        _ = Verify(root, package, activating: false); // Re-check revocation immediately before the code switch.
        Write(state with { Pending = null, Starting = package });
        selected = package;
        selectedThisProcess = true;
        AdvanceTransactionFor(package, InstallationStage.Switched, "PluginHotSwapStarting");
    }
    internal void RequireRestart() => restartRequired = true;
    public bool HasLocalState => Read() is { Pending: not null } or { Active: not null } or { Starting: not null } or { Rejected: not null } || HasUnresolvedTransaction;
    internal bool HasSelectionForThisProcess()
    {
        if (selectedThisProcess) return selected is not null || restartRequired;
        if (HasLocalState) return true;
        selectedThisProcess = true;
        return false;
    }
    public bool RestartRequired => restartRequired;
    public bool HasRevocationSnapshot => File.Exists(RevocationPath);
    public DesktopPluginTransactionStatus? ReadLatestTransaction()
    {
        var record = ReadTransaction();
        return record is null ? null : new(record.PreviousVersion, record.CandidateVersion, record.Stage, record.UpdatedAt);
    }
    public bool HasUnresolvedTransaction => ReadTransaction() is { Stage: not (InstallationStage.Committed or InstallationStage.RolledBack) };

    public bool CanOffer(Version version, Version current)
    {
        var state = Read();
        var newest = new[] { state.Active, state.Pending, state.Starting }
            .OfType<TrustedPackage>().Select(package => Version.Parse(VersionName(package))).Append(current).Max();
        return version > newest && version.ToString(3) != state.Rejected;
    }

    public void Stage(string stagingRoot, TrustedPackage package, Version current)
    {
        var manifest = Verify(stagingRoot, package, activating: false);
        using var fileLock = AcquireSelectionLock();
        if (!CanOffer(Version.Parse(manifest.Version), current))
            throw new InvalidOperationException("此插件版本已安装、已排队或曾启动失败。");

        var existing = ReadTransaction();
        if (existing is not null && existing.Stage is not (InstallationStage.Committed or InstallationStage.RolledBack))
            throw new InvalidOperationException("插件存在未完成的安装事务，拒绝覆盖候选版本。");

        var state = Read();
        var previous = state.Active ?? state.Previous;
        var previousVersion = previous is null ? string.Empty : VersionName(previous);
        var previousHash = previous is null ? string.Empty : PackageManifestHash(root, previous);
        var candidateHash = PackageManifestHash(stagingRoot, package);
        var now = DateTimeOffset.UtcNow;
        var transaction = new InstallationJournalEntry(1, Guid.NewGuid(), transactionProduct,
            previousVersion, manifest.Version, previousHash, candidateHash,
            InstallationStage.Prepared, false, now, now);
        WriteTransaction(transaction, "PluginUpdatePrepared");

        var destination = PackageVerifier.Resolve(root, package.Directory);
        var created = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (Directory.Exists(destination))
                Verify(root, package, activating: false);
            else
            {
                // Windows 可能短暂占用刚校验的 DLL。复用安装器的限时重试，不覆盖已有包、不更改权限。
                DirectoryActivation.Move(root, PackageVerifier.Resolve(stagingRoot, package.Directory), destination);
                created = true;
            }

            transaction = AdvanceTransaction(transaction, InstallationStage.Staged, "PluginPackageStaged");
            Write(state with { Pending = package });
        }
        catch (Exception error)
        {
            var cleanupSucceeded = true;
            try { if (created && Directory.Exists(destination)) Directory.Delete(destination, recursive: true); }
            catch { cleanupSucceeded = false; }
            var failed = transaction with
            {
                Stage = cleanupSucceeded ? InstallationStage.RolledBack : InstallationStage.NeedsManualRepair,
                FailureCode = error.GetType().Name,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            WriteTransaction(failed, cleanupSucceeded ? "PluginUpdateRolledBack" : "PluginUpdateNeedsManualRepair");
            throw;
        }
    }

    public OwnedStagingDirectory CreateManagedStagingDirectory() =>
        OwnedStagingDirectory.Create(PackageVerifier.Resolve(root, ".package-leases/" + channel.Id),
            cleanAbandoned: !HasUnresolvedTransaction);

    public string CreateStagingDirectory() =>
        Directory.CreateDirectory(PackageVerifier.Resolve(root, ".stage-" + Guid.NewGuid().ToString("N"))).FullName;

    internal TrustedPackage? Select(Version bundled, out string? recovery)
    {
        recovery = null;
        if (restartRequired) throw new InvalidOperationException("请重启 WPF 以恢复上一个可用的插件版本。");
        if (selectedThisProcess) return selected;
        using var fileLock = AcquireSelectionLock();
        var state = Read();
        state = RecoverUnselectedTransaction(state, out recovery);
        if (!File.Exists(Path.Combine(root, SelectionName + ".json")))
        {
            selectedThisProcess = true;
            return null;
        }
        if (state.Rejected is { } rejected) recovery = $"插件 {rejected} 更新失败，当前使用上一个可用版本。";
        if (state.Starting is { } interrupted)
        {
            state = state with { Starting = null, Rejected = VersionName(interrupted) };
            Write(state);
            FinishTransaction(interrupted, InstallationStage.RolledBack, "PluginUpdateInterruptedAndRolledBack");
            recovery = "上次插件启动中断，已恢复到上一个可用版本。";
        }
        else if (state.Pending is { } pending && Version.Parse(VersionName(pending)) > bundled)
        {
            selected = pending;
            Write(state with { Pending = null, Starting = pending });
            AdvanceTransactionFor(pending, InstallationStage.Switched, "PluginUpdateStarting");
            selectedThisProcess = true;
            return selected;
        }
        else if (state.Pending is { } superseded)
        {
            Write(state with { Pending = null });
            FinishTransaction(superseded, InstallationStage.RolledBack, "PluginUpdateSupersededByBundled");
        }

        selected = state.Active is { } active && Version.Parse(VersionName(active)) > bundled ? active : null;
        selectedThisProcess = true;
        return selected;
    }

    public void UpdateRevocations(DesktopPluginRevocationDocument document)
    {
        document.Validate();
        Directory.CreateDirectory(root);
        var temp = PackageVerifier.Resolve(root, ".revocations-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(document, PackageVerifier.Json));
            File.Move(temp, RevocationPath, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal bool IsRevoked(string version, string packageRoot, TrustedPackage package)
    {
        var path = RevocationPath;
        if (!File.Exists(path)) return false; // Existing installations remain usable offline before the first successful feed read.
        using var input = File.OpenRead(path);
        var document = JsonSerializer.Deserialize<DesktopPluginRevocationDocument>(input, PackageVerifier.Json)
            ?? throw new InvalidDataException("本地桌面插件撤销缓存损坏。");
        document.Validate();
        var digest = PackageManifestHash(packageRoot, package);
        return document.Revocations.Any(entry => entry.PluginId == channel.Id &&
            entry.Version == version && entry.ManifestSha256.Equals(digest, StringComparison.OrdinalIgnoreCase));
    }

    internal PluginManifest VerifySelected(TrustedPackage package) => Verify(root, package, activating: true);
    internal string PackageRoot => root;

    internal void Confirm(TrustedPackage package, Action? afterHealthy = null, bool sideBySide = false)
    {
        using var fileLock = AcquireSelectionLock();
        var state = Read();
        if (state.Starting?.Directory == package.Directory)
        {
            _ = Verify(root, package, activating: !sideBySide); // Recheck integrity and revocation; isolated generations must not be rejected for the old Default-context assembly.
            Write(state with { Active = package, Previous = state.Active, Starting = null, Rejected = null });
            AdvanceTransactionFor(package, InstallationStage.Healthy, "PluginUpdateHealthy");
            afterHealthy?.Invoke(); // Internal checkpoint for hard-termination acceptance.
            AdvanceTransactionFor(package, InstallationStage.Committed, "PluginUpdateCommitted");
        }
    }

    internal void Reject(TrustedPackage package, bool canLoadPreviousInThisProcess)
    {
        using var fileLock = AcquireSelectionLock();
        var state = Read();
        if (state.Starting?.Directory == package.Directory)
            state = state with { Starting = null, Rejected = VersionName(package) };
        else if (state.Active?.Directory == package.Directory)
            state = state with { Active = state.Previous, Previous = null, Rejected = VersionName(package) };
        Write(state);
        restartRequired = !canLoadPreviousInThisProcess;
        selected = state.Active;
        FinishTransaction(package, InstallationStage.RolledBack, "PluginUpdateRejected");
    }

    internal TrustedPackage? PreviousForThisProcess => selected;

    private PluginManifest Verify(string packageRoot, TrustedPackage package, bool activating)
    {
        var manifest = activating ? PackageVerifier.Verify(packageRoot, package, hostVersion) : PackageVerifier.VerifyForStaging(packageRoot, package, hostVersion);
        if (IsRevoked(manifest.Version, packageRoot, package))
            throw new InvalidDataException("此桌面插件版本已被管理员撤销，禁止安装或加载。");
        var expectedHost = hostVersion.ToString(3);
        if (manifest.Id != channel.Id || manifest.SchemaVersion != channel.Schema || manifest.WorkerProtocol != workerProtocol ||
            manifest.MinHostVersion != expectedHost || manifest.MaxHostVersion != expectedHost ||
            manifest.RequestedCapabilities.Length != 1 || manifest.RequestedCapabilities[0] != "navigation" ||
            !ValidEntryAssembly(manifest))
            throw new InvalidDataException("此更新包需要不同的插件接口、Worker 协议或数据结构。");

        const string hostManifest = "desktop-host.json";
        if (!package.Sha256.ContainsKey(hostManifest))
            throw new InvalidDataException("更新包缺少 WPF 发行基线文件清单。");
        var packageDirectory = PackageVerifier.Resolve(packageRoot, package.Directory);
        var hostFiles = JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(PackageVerifier.Resolve(packageDirectory, hostManifest)), PackageVerifier.Json);
        if (hostFiles is null || !hostFiles.ContainsKey("CRS.Plugin.Wpf.dll") ||
            !hostFiles.ContainsKey("CRS.Plugin.Abstractions.dll") || !hostFiles.ContainsKey("CRS.Worker.Ipc.dll"))
            throw new InvalidDataException("WPF 共享组件清单不完整。");
        foreach (var (file, expected) in hostFiles)
        {
            if (file != Path.GetFileName(file) || !file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("WPF 共享组件文件名无效。");
            using var input = File.OpenRead(PackageVerifier.Resolve(AppContext.BaseDirectory, file));
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("插件与当前 WPF 的共享组件不匹配。");
        }
        // A candidate cannot smuggle in a different copy of a host-owned dependency.
        // Plugin-private DLLs may differ from the currently running plugin; runtime admission still
        // checks loaded identities when the candidate is activated.
        foreach (var file in Directory.EnumerateFiles(packageDirectory, "*.dll"))
        {
            var hostFile = Path.Combine(AppContext.BaseDirectory, Path.GetFileName(file));
            if (!File.Exists(hostFile)) continue;
            using var original = File.OpenRead(hostFile);
            using var candidate = File.OpenRead(file);
            if (!SHA256.HashData(original).SequenceEqual(SHA256.HashData(candidate)))
                throw new InvalidDataException("插件包包含与宿主不兼容的共享组件：" + Path.GetFileName(file));
        }
        if (manifest.HotSwapMode == "side-by-side-v1" &&
            (!Version.TryParse(manifest.Version, out var generationVersion) ||
             generationVersion.Build < 0 || generationVersion.Revision >= 0 ||
             generationVersion.ToString(3) != manifest.Version))
            throw new InvalidDataException("候选插件发行版本无效。");
        return manifest;
    }

    private bool ValidEntryAssembly(PluginManifest manifest)
    {
        // The same assembly identity is safe in isolated AssemblyLoadContexts; changing the
        // assembly name breaks WPF XAML compilation and is not required for side-by-side loading.
        return manifest.HotSwapMode is null or "side-by-side-v1" &&
            manifest.EntryAssembly == channel.EntryAssembly &&
            (manifest.HotSwapMode is null ||
             (Version.TryParse(manifest.Version, out var version) && version.Build >= 0 &&
              version.Revision < 0 && version.ToString(3) == manifest.Version));
    }

    private Selection RecoverUnselectedTransaction(Selection state, out string? recovery)
    {
        recovery = null;
        var record = ReadTransaction();
        if (record is null || record.Stage is InstallationStage.Committed or InstallationStage.RolledBack)
            return state;
        if (record.Product != transactionProduct || record.NewFactsPossible ||
            !Version.TryParse(record.CandidateVersion, out var candidateVersion) ||
            candidateVersion.Build < 0 || candidateVersion.Revision >= 0 || candidateVersion.ToString(3) != record.CandidateVersion)
            throw new InvalidDataException("插件恢复事务身份或版本无效。");

        var candidateDirectory = $"{channel.Id}/{record.CandidateVersion}";
        if (state.Starting?.Directory == candidateDirectory)
            return state; // Select rejects an interrupted startup before loading any candidate code.

        if (state.Active?.Directory == candidateDirectory)
        {
            if (state.Pending is not null || state.Starting is not null)
                throw new InvalidDataException("插件恢复存在冲突的版本选择。");
            if (MatchesRecordedPackage(state.Active, record.CandidateManifestSha256))
            {
                AdvanceTransaction(record with { FailureCode = null }, InstallationStage.Committed, "PluginUpdateRecoveredCommitted");
                recovery = "已核验并确认上次插件安装。";
                return state;
            }

            var previous = state.Previous is { } old && VersionName(old) == record.PreviousVersion &&
                MatchesRecordedPackage(old, record.PreviousManifestSha256) ? old : null;
            state = state with { Active = previous, Previous = null, Rejected = record.CandidateVersion };
            Write(state);
            AdvanceTransaction(record, InstallationStage.RolledBack, "PluginUpdateRecoveredInvalidActive");
            recovery = "候选插件校验失败，已恢复上一可信版本或预装版本。";
            return state;
        }
        if (state.Pending?.Directory == candidateDirectory)
        {
            if (state.Starting is not null) throw new InvalidDataException("插件恢复存在冲突的启动记录。");
            if (MatchesRecordedPackage(state.Pending, record.CandidateManifestSha256))
            {
                if (record.Stage != InstallationStage.Staged)
                    AdvanceTransaction(record, InstallationStage.Staged, "PluginUpdateRecoveredPending");
                return state; // Normal startup still needs to validate the page and confirm activation.
            }
            state = state with { Pending = null, Rejected = record.CandidateVersion };
            Write(state);
        }
        else if (state.Pending is not null || state.Starting is not null || state.Previous?.Directory == candidateDirectory)
            throw new InvalidDataException("插件恢复选择与当前事务不一致。");

        // No active selection refers to this generation. Preserve the package as evidence,
        // never recursively delete unknown partial files or touch another plugin's directory.
        var candidatePath = PackageVerifier.Resolve(root, candidateDirectory);
        if (Directory.Exists(candidatePath))
        {
            _ = UpgradeFiles.Inventory(candidatePath, live: false);
            var evidence = UpgradeFiles.Child(root, ".recovery/" + channel.Id + "/" + record.TransactionId.ToString("N"));
            Directory.CreateDirectory(evidence);
            DirectoryActivation.Move(root, candidatePath, UpgradeFiles.Child(evidence, "candidate-" + Guid.NewGuid().ToString("N")));
        }
        AdvanceTransaction(record, InstallationStage.RolledBack, "PluginUpdateRecoveredBeforeActivation");
        recovery = "未完成的插件更新已撤销，候选文件保留以供检查。";
        return state;
    }

    private bool MatchesRecordedPackage(TrustedPackage package, string digest)
    {
        try
        {
            Verify(root, package, activating: false);
            return UpgradeFiles.Equal(PackageManifestHash(root, package), digest);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
        { return false; }
    }

    // This store preserves a synchronous API for the selection lock and atomic transaction.
    // The underlying shared installer journal is asynchronous and captures its caller's
    // synchronization context. Start its work on the pool, never on the WPF dispatcher.
    private InstallationJournalEntry? ReadTransaction() =>
        Task.Run(() => transactionJournal.ReadAsync(CancellationToken.None)).GetAwaiter().GetResult();

    private InstallationJournalEntry AdvanceTransaction(InstallationJournalEntry record,
        InstallationStage stage, string eventName)
    {
        var next = record with { Stage = stage, UpdatedAt = DateTimeOffset.UtcNow };
        WriteTransaction(next, eventName);
        return next;
    }

    private void AdvanceTransactionFor(TrustedPackage package, InstallationStage stage, string eventName)
    {
        var record = ReadTransaction();
        if (record is null || record.CandidateVersion != VersionName(package)) return;
        AdvanceTransaction(record, stage, eventName);
    }

    private void FinishTransaction(TrustedPackage package, InstallationStage stage, string eventName)
    {
        var record = ReadTransaction();
        if (record is null || record.CandidateVersion != VersionName(package) ||
            record.Stage is InstallationStage.Committed or InstallationStage.RolledBack) return;
        AdvanceTransaction(record, stage, eventName);
    }

    private void WriteTransaction(InstallationJournalEntry record, string eventName)
    {
        Task.Run(() => transactionJournal.WriteAsync(record, CancellationToken.None)).GetAwaiter().GetResult();
        // The journal above is the authoritative state. A secondary diagnostic log
        // failure must not turn a durable Committed transaction into a rollback.
        try
        {
            Task.Run(() => transactionLog.WriteAsync("Information", eventName, record.TransactionId,
                new Dictionary<string, object?>
                {
                    ["product"] = record.Product,
                    ["version"] = record.CandidateVersion,
                    ["stage"] = record.Stage.ToString()
                }, CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Plugin update diagnostic log unavailable: {0}, {1}", eventName, error.GetType().Name);
        }
    }

    private static string PackageManifestHash(string packageRoot, TrustedPackage package)
    {
        var manifest = PackageVerifier.Resolve(PackageVerifier.Resolve(packageRoot, package.Directory), "plugin.json");
        using var input = File.OpenRead(manifest);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private FileStream AcquireSelectionLock()
    {
        Directory.CreateDirectory(root);
        return new FileStream(PackageVerifier.Resolve(root, SelectionName + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private Selection Read()
    {
        var path = PackageVerifier.Resolve(root, SelectionName + ".json");
        if (!File.Exists(path)) return new();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<Selection>(input, PackageVerifier.Json)
            ?? throw new InvalidDataException("桌面插件更新记录损坏。");
    }

    private void Write(Selection state)
    {
        var temp = PackageVerifier.Resolve(root, ".selection-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state, PackageVerifier.Json));
            File.Move(temp, PackageVerifier.Resolve(root, SelectionName + ".json"), overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private string VersionName(TrustedPackage package)
    {
        var version = package.Directory.Split('/').Last();
        if (Version.TryParse(version, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0 &&
            package.Directory == $"{channel.Id}/{parsed.ToString(3)}") return parsed.ToString(3);
        throw new InvalidDataException("桌面插件版本记录无效。");
    }
}
