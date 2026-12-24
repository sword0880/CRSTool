using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CRS.Installer.Core.Transactions;
using CRS.Update.Core;

namespace CRS.Installer.Core.Packages;

/// <summary>V2 carries only the selected plugin. Always rebuild from the verified local generation.</summary>
public static class WorkerPluginBundle
{
    public const string Metadata = "plugin-update.json";
    private const string Index = "trusted-background-plugins.json";
    private const string Manifest = "release.json";
    private const string XueqiuMarker = "xueqiuPluginUpgradeFromSha256";
    private const string NationalMarker = "nationalTeamPluginUpgradeFromSha256";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Bundle(int Format, string WorkerVersion, string CoreSha256, string PluginId,
        string Version, Dictionary<string, string> Files);

    private static (string Channel, string Marker) Identity(string id) => id switch
    {
        "crs.national-team" => ("NationalTeam", NationalMarker),
        "crs.xueqiu-watch" => ("XueqiuWatch", XueqiuMarker),
        _ => throw new InvalidDataException("Unknown Worker plugin.")
    };

    private static JsonNode Read(string root, string file, string? digest = null)
    {
        var path = UpgradeFiles.Child(root, file);
        if (new FileInfo(path).Length is <= 0 or > 2 * 1024 * 1024 ||
            (digest != null && !UpgradeFiles.Equal(digest, UpgradeFiles.Hash(path))))
            throw new InvalidDataException("Invalid plugin update metadata.");
        return JsonNode.Parse(File.ReadAllBytes(path), documentOptions: new() { AllowDuplicateProperties = false })
            ?? throw new InvalidDataException("Empty plugin update metadata.");
    }

    private static WorkerReleaseManifest Formal(PackageVerificationResult release) =>
        release.IsValid && release.Manifest is { Development: false } manifest ? manifest :
            throw new InvalidDataException("Expected a verified production Worker.");

    private static JsonObject Entry(JsonArray index, string id) =>
        index.OfType<JsonObject>().Single(item => item["id"]?.GetValue<string>() == id);

    public static string Create(PackageVerificationResult baseline, PackageVerificationResult merged,
        string id, string output)
    {
        var worker = Formal(baseline);
        var next = Formal(merged);
        ReleaseUpgradePolicy.Check(baseline, merged, id);
        var core = WorkerCoreFingerprint.Compute(baseline.PackageDirectory);
        var entry = Entry(Read(merged.PackageDirectory, Index, next.Files[Index]).AsArray(), id);
        var version = entry["version"]!.GetValue<string>();
        var prefix = $"Plugins/{id}/{version}/";
        var files = entry["files"]!.Deserialize<Dictionary<string,string>>()!;
        var bundle = new Bundle(2, worker.Version, core, id, version, files);
        var name = WorkerCoreFingerprint.AssetName(Identity(id).Channel, version, worker.Version, baseline.ManifestSha256, core);
        Directory.CreateDirectory(output);
        var path = UpgradeFiles.Child(output, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var stream = archive.CreateEntry(Metadata).Open()) JsonSerializer.Serialize(stream, bundle);
        foreach (var key in files.Keys.Order(StringComparer.Ordinal))
            archive.CreateEntryFromFile(UpgradeFiles.Child(merged.PackageDirectory, prefix + key), prefix + key);
        return path;
    }

    public static async Task<PackageVerificationResult> MaterializeAsync(PackageVerificationResult current,
        string delta, string id, string target, CancellationToken token = default)
    {
        var worker = Formal(current);
        var marker = Identity(id).Marker;
        var source = current.PackageDirectory;
        var bundle = Read(delta, Metadata).Deserialize<Bundle>();
        if (bundle is not { Format: 2, Files.Count: > 0 } || bundle.PluginId != id ||
            bundle.WorkerVersion != worker.Version || !UpgradeFiles.Equal(bundle.CoreSha256, WorkerCoreFingerprint.Compute(source)) ||
            !Version.TryParse(bundle.Version, out var v) || v.Build < 0 || v.Revision >= 0 || v.ToString(3) != bundle.Version)
            throw new InvalidDataException("Incompatible Worker plugin bundle.");

        var index = Read(source, Index, worker.Files[Index]).AsArray();
        var entry = Entry(index, id);
        var old = entry["version"]!.GetValue<string>();
        if (v <= Version.Parse(old)) throw new InvalidDataException("Plugin version must increase.");
        var prefix = $"Plugins/{id}/{bundle.Version}/";
        var actual = UpgradeFiles.Inventory(delta, live: false, token);
        if (actual.Count != bundle.Files.Count + 1 || bundle.Files.Any(pair =>
                pair.Key.Contains('\\') || !actual.TryGetValue(prefix + pair.Key, out var hash) || !UpgradeFiles.Equal(hash, pair.Value)))
            throw new InvalidDataException("Plugin payload inventory mismatch.");

        var release = Read(source, Manifest, current.ManifestSha256).AsObject();
        var files = release["files"]!.AsObject();
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("Candidate path already exists.");
        UpgradeFiles.RejectLinks(target);
        Directory.CreateDirectory(target);
        foreach (var relative in worker.Files.Keys)
        {
            if (relative == Index) continue;
            if (relative.StartsWith($"Plugins/{id}/{old}/", StringComparison.Ordinal)) files.Remove(relative);
            else Copy(source, relative);
        }
        foreach (var (key, digest) in bundle.Files)
        {
            Copy(delta, prefix + key);
            files.Add(prefix + key, digest);
        }
        entry["version"] = bundle.Version;
        entry["directory"] = id + "/" + bundle.Version;
        entry["files"] = JsonSerializer.SerializeToNode(bundle.Files);
        files[Index] = Write(Index, index);
        release.Remove(NationalMarker);
        release.Remove(XueqiuMarker);
        release[marker] = current.ManifestSha256;
        var candidate = await new WorkerPackageVerifier().VerifyAsync(target, Write(Manifest, release), token);
        _ = Formal(candidate);
        ReleaseUpgradePolicy.Check(current, candidate, id);
        if (!UpgradeFiles.Equal(bundle.CoreSha256, WorkerCoreFingerprint.Compute(target)))
            throw new InvalidDataException("Plugin changed Worker core.");
        return candidate;

        void Copy(string root, string name)
        {
            token.ThrowIfCancellationRequested();
            var destination = UpgradeFiles.Child(target, name);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(UpgradeFiles.Child(root, name), destination);
        }

        string Write(string name, JsonNode node)
        {
            var path = UpgradeFiles.Child(target, name);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) JsonSerializer.Serialize(stream, node);
            return UpgradeFiles.Hash(path);
        }
    }
}
