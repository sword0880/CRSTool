namespace CRS.Update.Core;

/// <summary>The installed Worker identity that a plugin package must match.</summary>
public sealed record WorkerPluginBaseline(string WorkerVersion, string ReleaseHash, string? CoreHash,
    IReadOnlyDictionary<string, Version> Installed);

/// <summary>Why the newest release is not selected. Shown to the user, never used as an installation authority.</summary>
public enum PluginCandidateReason { None, NoNewerRelease, NeedsWorkerUpgrade, MissingDigest, DuplicateAsset, Incomplete, Revoked }

public sealed record PluginCandidate(PluginDefinition Plugin, Version Version, string Tag, ReleaseAsset Asset, bool UsesCore);

/// <summary>
/// The selected compatible candidate, and the newest release seen when it is not installable here.
/// <see cref="Newest"/> may be higher than <see cref="Candidate"/>; then <see cref="Reason"/> explains why.
/// </summary>
public sealed record PluginResolution(PluginDefinition Plugin, Version Installed, PluginCandidate? Candidate,
    Version? Newest, PluginCandidateReason Reason)
{
    public string State => Candidate is not null ? "Available" : Reason switch
    {
        PluginCandidateReason.NoNewerRelease => "Current",
        PluginCandidateReason.Incomplete => "Unknown",
        PluginCandidateReason.MissingDigest => "Unverifiable",
        PluginCandidateReason.Revoked => "Revoked",
        _ => "BaselineMismatch"
    };
}

/// <summary>
/// Single compatibility resolver for Worker plugin packages. Discovery, download and the update agent all use it,
/// so the same release list always yields the same decision.
/// </summary>
public static class WorkerPluginCompatibility
{
    public static PluginResolution Resolve(PluginDefinition plugin, WorkerPluginBaseline baseline, ReleaseListing listing,
        IReadOnlySet<string>? revokedTags = null)
    {
        if (plugin.Worker is null || !baseline.Installed.TryGetValue(plugin.Id, out var installed))
            throw new InvalidDataException("Plugin is not installed in this Worker.");
        if (!Version.TryParse(baseline.WorkerVersion, out _) || !IsHash(baseline.ReleaseHash) ||
            (baseline.CoreHash is not null && !IsHash(baseline.CoreHash)))
            throw new InvalidDataException("Unknown Worker release baseline.");

        PluginCandidate? best = null;
        Version? newest = null;
        var reasons = new Dictionary<Version, PluginCandidateReason>();
        foreach (var release in listing.Releases)
        {
            if (!release.Tag.StartsWith(plugin.TagPrefix, StringComparison.Ordinal) ||
                ParseVersion(release.Tag[plugin.TagPrefix.Length..]) is not { } version || version <= installed) continue;
            // A release without any Worker package for this plugin (for example Desktop only) is not a Worker update.
            var prefix = $"CRS.{plugin.Channel}.Worker-{version.ToString(3)}-worker-";
            if (!release.Assets.Any(x => x.Name.StartsWith(prefix, StringComparison.Ordinal) &&
                    x.Name.EndsWith("-win-x64.zip", StringComparison.Ordinal))) continue;
            if (newest is null || version > newest) newest = version;
            if (revokedTags?.Contains(release.Tag) == true)
            {
                reasons[version] = PluginCandidateReason.Revoked;
                continue;
            }
            var (candidate, reason) = Match(plugin, baseline, release, version);
            if (candidate is not null)
            {
                if (best is null || version > best.Version) best = candidate;
            }
            else reasons[version] = reason;
        }

        if (best is not null)
            return new(plugin, installed, best, newest, best.Version == newest ? PluginCandidateReason.None :
                reasons.GetValueOrDefault(newest!, PluginCandidateReason.NeedsWorkerUpgrade));
        if (newest is null)
            return new(plugin, installed, null, null, listing.Complete ? PluginCandidateReason.NoNewerRelease : PluginCandidateReason.Incomplete);
        return new(plugin, installed, null, newest, listing.Complete ? reasons[newest] : PluginCandidateReason.Incomplete);
    }

    // V2 binds to the host core and survives other plugins' updates. V1 binds to the full manifest and remains for old clients.
    private static (PluginCandidate?, PluginCandidateReason) Match(PluginDefinition plugin, WorkerPluginBaseline baseline,
        PublishedRelease release, Version version)
    {
        var reason = PluginCandidateReason.NeedsWorkerUpgrade;
        foreach (var core in baseline.CoreHash is null ? [null] : new[] { baseline.CoreHash, null })
        {
            var name = WorkerCoreFingerprint.AssetName(plugin.Channel, version.ToString(3), baseline.WorkerVersion, baseline.ReleaseHash, core);
            var count = release.Assets.Count(x => x.Name == name);
            if (count == 0) continue;
            if (count > 1) { reason = PluginCandidateReason.DuplicateAsset; continue; }
            var asset = release.Single(name)!;
            if (asset.Sha256 is null) { reason = PluginCandidateReason.MissingDigest; continue; }
            return (new(plugin, version, release.Tag, asset, core is not null), PluginCandidateReason.None);
        }
        return (null, reason);
    }

    public static Version? ParseVersion(string? text) => Version.TryParse(text, out var version) &&
        version.Build >= 0 && version.Revision < 0 && version.ToString(3) == text ? version : null;

    private static bool IsHash(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);
}
