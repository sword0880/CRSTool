using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace CRS.PluginHost;

public sealed record DesktopPluginChannel(string Id, string Name, string TagPrefix, string AssetName, int Schema, string EntryAssembly)
{
    public static DesktopPluginChannel Xueqiu { get; } =
        new("crs.xueqiu-watch", "观点追踪", "plugin-xueqiu-watch-v", "XueqiuWatch", 1, "CRS.Plugins.XueqiuWatch.Wpf.dll");
    public static DesktopPluginChannel NationalTeam { get; } =
        new("crs.national-team", "国家队", "plugin-national-team-v", "NationalTeam", 2, "CRS.Plugins.NationalTeamWatch.dll");
}

/// <summary>Owns per-user code selection for a desktop plugin and a specific WPF build.</summary>
public sealed class DesktopPluginUpdateStore(string storageRoot, Version hostVersion, Guid hostBuild, int workerProtocol, DesktopPluginChannel channel)
{
    private readonly string root = PackageVerifier.Resolve(storageRoot, $"desktop-updates/{hostVersion.ToString(3)}/{hostBuild:N}");
    public DesktopPluginChannel Channel => channel;
    private string SelectionName => channel == DesktopPluginChannel.Xueqiu ? "selection" : channel.Id;
    private bool selectedThisProcess;
    private bool restartRequired;
    private TrustedPackage? selected;

    private sealed record Selection(TrustedPackage? Active = null, TrustedPackage? Previous = null,
        TrustedPackage? Pending = null, TrustedPackage? Starting = null, string? Rejected = null);

    public string? PendingVersion => Read().Pending is { } package ? VersionName(package) : null;
    internal bool HasSelectionForThisProcess()
    {
        if (selectedThisProcess) return selected is not null || restartRequired;
        if (Read() is { Pending: not null } or { Active: not null } or { Starting: not null } or { Rejected: not null }) return true;
        selectedThisProcess = true;
        return false;
    }
    public bool RestartRequired => restartRequired;

    public bool CanOffer(Version version, Version current)
    {
        var state = Read();
        var newest = new[] { state.Active, state.Pending, state.Starting }
            .OfType<TrustedPackage>().Select(package => Version.Parse(VersionName(package))).Append(current).Max();
        return version > newest && version.ToString(3) != state.Rejected;
    }

    public void Stage(string stagingRoot, TrustedPackage package, Version current)
    {
        var manifest = Verify(stagingRoot, package);
        using var fileLock = AcquireSelectionLock();
        if (!CanOffer(Version.Parse(manifest.Version), current))
            throw new InvalidOperationException("此插件版本已安装、已排队或曾启动失败。");

        var destination = PackageVerifier.Resolve(root, package.Directory);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (Directory.Exists(destination))
            Verify(root, package);
        else
            Directory.Move(PackageVerifier.Resolve(stagingRoot, package.Directory), destination);
        Write(Read() with { Pending = package });
    }

    public string CreateStagingDirectory() =>
        Directory.CreateDirectory(PackageVerifier.Resolve(root, ".stage-" + Guid.NewGuid().ToString("N"))).FullName;

    internal TrustedPackage? Select(Version bundled, out string? recovery)
    {
        recovery = null;
        if (restartRequired) throw new InvalidOperationException("请重启 WPF 以恢复上一个可用的插件版本。");
        if (selectedThisProcess) return selected;
        if (!File.Exists(Path.Combine(root, SelectionName + ".json")))
        {
            selectedThisProcess = true;
            return null;
        }

        using var fileLock = AcquireSelectionLock();
        var state = Read();
        if (state.Rejected is { } rejected) recovery = $"插件 {rejected} 更新失败，当前使用上一个可用版本。";
        if (state.Starting is { } interrupted)
        {
            state = state with { Starting = null, Rejected = VersionName(interrupted) };
            Write(state);
            recovery = "上次插件启动中断，已恢复到上一个可用版本。";
        }
        else if (state.Pending is { } pending && Version.Parse(VersionName(pending)) > bundled)
        {
            selected = pending;
            Write(state with { Pending = null, Starting = pending });
            selectedThisProcess = true;
            return selected;
        }
        else if (state.Pending is not null) Write(state with { Pending = null });

        selected = state.Active is { } active && Version.Parse(VersionName(active)) > bundled ? active : null;
        selectedThisProcess = true;
        return selected;
    }

    internal PluginManifest VerifySelected(TrustedPackage package) => Verify(root, package);
    internal string PackageRoot => root;

    internal void Confirm(TrustedPackage package)
    {
        using var fileLock = AcquireSelectionLock();
        var state = Read();
        if (state.Starting?.Directory == package.Directory)
            Write(state with { Active = package, Previous = state.Active, Starting = null, Rejected = null });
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
    }

    internal TrustedPackage? PreviousForThisProcess => selected;

    private PluginManifest Verify(string packageRoot, TrustedPackage package)
    {
        var manifest = PackageVerifier.Verify(packageRoot, package, hostVersion);
        var expectedHost = hostVersion.ToString(3);
        if (manifest.Id != channel.Id || manifest.SchemaVersion != channel.Schema || manifest.WorkerProtocol != workerProtocol ||
            manifest.MinHostVersion != expectedHost || manifest.MaxHostVersion != expectedHost ||
            manifest.RequestedCapabilities.Length != 1 || manifest.RequestedCapabilities[0] != "navigation" ||
            manifest.EntryAssembly != channel.EntryAssembly)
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
        return manifest;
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
