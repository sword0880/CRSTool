using System.Text.Json;
using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Transactions;

/// <summary>Separate identity record survives rewrites of the Worker journal by older Worker binaries.</summary>
public sealed record PluginRecoveryScope(string TransactionId, string PluginId, string PreviousReleaseHash,
    string CandidateReleaseHash, string PreviousPluginVersion, string CandidatePluginVersion)
{
    public static bool Supported(string? id) => CRS.Update.Core.PluginRegistry.FindWorker(id) is not null;

    private static string PathFor(string data, string id) =>
        UpgradeFiles.Child(data, "maintenance/plugin-" + Guid.ParseExact(id, "N").ToString("N") + ".json");

    public static void Create(string data, WorkerUpgradeRecord record, string pluginId,
        PackageVerificationResult previous, PackageVerificationResult candidate)
    {
        ReleaseUpgradePolicy.Check(previous, candidate, pluginId);
        var scope = new PluginRecoveryScope(record.Id, pluginId, record.PreviousReleaseHash,
            record.CandidateReleaseHash, VersionOf(previous, pluginId), VersionOf(candidate, pluginId));
        scope.Validate(record);
        UpgradeFiles.WriteNewJson(PathFor(data, record.Id), scope);
    }

    private static string VersionOf(PackageVerificationResult package, string id)
    {
        var path = UpgradeFiles.Child(package.PackageDirectory, "trusted-background-plugins.json");
        if (new FileInfo(path).Length > 2 * 1024 * 1024)
            throw new InvalidDataException("Plugin index exceeds limit.");
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        return json.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == id)
            .GetProperty("version").GetString()!;
    }

    public static PluginRecoveryScope? Read(string data, WorkerUpgradeRecord record)
    {
        var path = PathFor(data, record.Id);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length is <= 0 or > 4096)
            throw new InvalidDataException("Plugin recovery scope length is invalid.");
        var scope = JsonSerializer.Deserialize<PluginRecoveryScope>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("Plugin recovery scope is missing.");
        scope.Validate(record);
        return scope;
    }

    private void Validate(WorkerUpgradeRecord record)
    {
        if (TransactionId != record.Id || !Supported(PluginId) ||
            !UpgradeFiles.Equal(PreviousReleaseHash, record.PreviousReleaseHash) ||
            !UpgradeFiles.Equal(CandidateReleaseHash, record.CandidateReleaseHash) ||
            record.PreviousVersion != record.CandidateVersion ||
            !Version.TryParse(PreviousPluginVersion, out var previous) ||
            !Version.TryParse(CandidatePluginVersion, out var candidate) || previous >= candidate)
            throw new InvalidDataException("Plugin recovery scope does not match the Worker generation.");
    }

    public static void RequireRecoverySelection(string data, WorkerUpgradeRecord record,
        UpgradeRecoveryAction action, string? expectedPluginId)
    {
        var scope = Read(data, record);
        if (expectedPluginId is not null)
        {
            if (!Supported(expectedPluginId) || scope?.PluginId != expectedPluginId)
                throw new InvalidOperationException("Plugin recovery selection does not match this transaction.");
        }
        else if (action != UpgradeRecoveryAction.Status && (scope is not null ||
            (record.PreviousVersion == record.CandidateVersion && action != UpgradeRecoveryAction.ResumeConfirmed)))
            throw new InvalidOperationException("Plugin recovery requires its dedicated command and verified plugin scope.");
    }
}
