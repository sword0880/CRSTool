using System.Text.Json;
using System.Text.RegularExpressions;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Packages;

public static class ReleaseUpgradePolicy
{
    private static JsonElement Read(string root, string relative, long max = 2 * 1024 * 1024)
    {
        var path = UpgradeFiles.Child(root, relative);
        if (new FileInfo(path).Length > max) throw new InvalidDataException("Release metadata exceeds limit.");
        using var parsed = JsonDocument.Parse(File.ReadAllBytes(path));
        return parsed.RootElement.Clone();
    }
    private static JsonElement Metadata(PackageVerificationResult p) => Read(p.PackageDirectory, "release.json");
    private static void Require(bool value, string message) { if (!value) throw new InvalidDataException(message); }
    private static readonly string[] Markers = ["xueqiuPluginUpgradeFromSha256", "nationalTeamPluginUpgradeFromSha256"];
    public static int? ProgramLayout(PackageVerificationResult package)
    {
        var release = Metadata(package);
        if (!release.TryGetProperty("programLayoutProtocol", out var protocol))
            return null;
        return protocol.ValueKind == JsonValueKind.Number && protocol.TryGetInt32(out var value) && value == 1
            ? value
            : throw new InvalidDataException("Worker 程序事务目录协议不受支持。");
    }

    public static TimeSpan MigrationBudget(PackageVerificationResult p)
    {
        var release = Metadata(p);
        if (!release.TryGetProperty("storageMigrations", out var plans)) return TimeSpan.Zero;
        Require(plans.ValueKind == JsonValueKind.Array && plans.GetArrayLength() <= 4, "Invalid storage migration plan.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int total = 0;
        foreach (var plan in plans.EnumerateArray())
        {
            var id = plan.GetProperty("pluginId").GetString()!;
            var migration = plan.GetProperty("migrationId").GetString()!;
            var deadline = plan.GetProperty("timeoutSeconds").GetInt32();
            Require(plan.EnumerateObject().Count() == 3 && Regex.IsMatch(id, "^[a-z0-9][a-z0-9.-]{0,79}$") &&
                Regex.IsMatch(migration, "^[a-z0-9][a-z0-9.-]{0,79}$") && ids.Add(id) && deadline is >= 1 and <= 600,
                "Invalid storage migration identity or timeout.");
            total += deadline;
        }
        Require(total <= 1200 && (total == 0 || p.Manifest!.Files.ContainsKey("Runner/CRS.Worker.PluginRunner.exe")),
            "Storage migration budget exceeded or runner missing.");
        return TimeSpan.FromSeconds(total);
    }

    public static void VerifyReceipt(string data, WorkerUpgradeRecord record, PackageVerificationResult active)
    {
        if (MigrationBudget(active) == TimeSpan.Zero)
        {
            Require(record.StorageMigrationReceiptHash is null, "Unexpected migration receipt.");
            return;
        }
        var path = UpgradeFiles.Child(data, "maintenance/" + record.Id + "/storage-migrations.json");
        Require(UpgradeFiles.Equal(UpgradeFiles.Hash(path), record.StorageMigrationReceiptHash),
            "Worker storage migration receipt is absent or altered.");
    }

    public static void Check(PackageVerificationResult old, PackageVerificationResult candidate, string? pluginId)
    {
        var previous = old.Manifest!;
        var next = candidate.Manifest!;
        var a = Metadata(old);
        var b = Metadata(candidate);
        _ = MigrationBudget(candidate);
        if (pluginId is null)
        {
            Require(!Markers.Any(x => b.TryGetProperty(x, out _)), "Worker full upgrade requires a full release, not a plugin delta.");
            Require(next.SupportsUpgradeFrom(previous.Version),
                $"Worker upgrade source/version is incompatible: installed {previous.Version}, target {next.Version}, " +
                (next.MinimumUpgradeFromVersion is { } minimum ? $"minimum compatible version {minimum}." :
                    $"allowed source versions [{string.Join(", ", next.UpgradeFromVersions)}]."));
            return;
        }
        var (marker, assembly, entryType, schema, migrationType) = pluginId switch
        {
            "crs.xueqiu-watch" => (Markers[0], "CRS.Plugins.XueqiuWatch.Jobs.dll",
                "CRS.Plugins.XueqiuWatch.Jobs.XueqiuBackgroundEntry", 1, (string?)null),
            "crs.national-team" => (Markers[1], "CRS.Plugins.NationalTeam.Jobs.dll",
                "CRS.Plugins.NationalTeam.Jobs.NationalTeamBackgroundEntry", 2,
                "CRS.Plugins.NationalTeam.Jobs.NationalTeamStorageMigrationEntry"),
            _ => throw new InvalidDataException("Unsupported plugin update channel.")
        };
        Require(previous.Version == next.Version && UpgradeFiles.Equal(b.GetProperty(marker).GetString(), old.ManifestSha256) &&
            !Markers.Any(x => x != marker && b.TryGetProperty(x, out _)) &&
            MigrationBudget(old) == TimeSpan.Zero && MigrationBudget(candidate) == TimeSpan.Zero, "Plugin baseline or migration contract invalid.");
        foreach (var key in a.EnumerateObject().Select(x => x.Name).Union(b.EnumerateObject().Select(x => x.Name)))
            if (key != "files" && !Markers.Contains(key))
                Require(a.TryGetProperty(key, out var x) && b.TryGetProperty(key, out var y) && JsonElement.DeepEquals(x,y),
                    "Plugin update changes Worker release metadata.");
        var (oldEntry, oldPrefix, oldIndex) = Plugin(old);
        var (newEntry, newPrefix, newIndex) = Plugin(candidate);
        Require(Version.Parse(newEntry.GetProperty("version").GetString()!) > Version.Parse(oldEntry.GetProperty("version").GetString()!),
            "Plugin version must increase.");
        Require(oldIndex.Length == newIndex.Length && oldIndex.Zip(newIndex).All(x => JsonElement.DeepEquals(x.First, x.Second)),
            "Plugin update changes another plugin.");
        foreach (var key in previous.Files.Keys.Union(next.Files.Keys, StringComparer.OrdinalIgnoreCase))
        {
            if (key == "trusted-background-plugins.json") continue;
            if (key.StartsWith(oldPrefix, StringComparison.Ordinal))
                Require(!next.Files.ContainsKey(key), "Old plugin file retained.");
            else if (key.StartsWith(newPrefix, StringComparison.Ordinal))
                Require(!previous.Files.ContainsKey(key) && newEntry.GetProperty("files").TryGetProperty(key[newPrefix.Length..], out var hash)
                    && UpgradeFiles.Equal(hash.GetString(), next.Files[key]), "New plugin inventory mismatch.");
            else Require(previous.Files.TryGetValue(key, out var h1) && next.Files.TryGetValue(key, out var h2) &&
                UpgradeFiles.Equal(h1,h2), "Plugin update changes unrelated Worker files.");
        }
        foreach (var file in newEntry.GetProperty("files").EnumerateObject())
            Require(next.Files.TryGetValue(newPrefix + file.Name, out var hash) && UpgradeFiles.Equal(file.Value.GetString(), hash),
                "Missing plugin file.");

        (JsonElement Entry, string Prefix, JsonElement[] Other) Plugin(PackageVerificationResult p)
        {
            var index = Read(p.PackageDirectory, "trusted-background-plugins.json").EnumerateArray().ToArray();
            var selected = index.Single(x => x.GetProperty("id").GetString() == pluginId);
            var version = selected.GetProperty("version").GetString()!;
            Require(Regex.IsMatch(version, @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$") &&
                selected.GetProperty("directory").GetString() == pluginId + "/" + version &&
                selected.GetProperty("files").TryGetProperty(assembly, out _) &&
                selected.GetProperty("files").TryGetProperty("plugin.json", out _), "Plugin index invalid.");
            var prefix = "Plugins/" + pluginId + "/" + version + "/";
            var m = Read(p.PackageDirectory, prefix + "plugin.json", 64 * 1024);
            var entry = m.GetProperty("backgroundEntry");
            Require(m.GetProperty("id").GetString() == pluginId && m.GetProperty("version").GetString() == version &&
                m.GetProperty("hostContract").GetString() == "2.0" && m.GetProperty("schemaVersion").GetInt32() == schema &&
                entry.GetProperty("assembly").GetString() == assembly && entry.GetProperty("type").GetString() == entryType,
                "Plugin host or storage contract mismatch.");
            var hasMigration = m.TryGetProperty("storageMigrationEntry", out var storage);
            Require(migrationType is null ? !hasMigration : hasMigration && storage.GetProperty("assembly").GetString() == assembly &&
                storage.GetProperty("type").GetString() == migrationType, "Plugin migration contract mismatch.");
            return (selected, prefix, index.Where(x => x.GetProperty("id").GetString() != pluginId).ToArray());
        }
    }
}
