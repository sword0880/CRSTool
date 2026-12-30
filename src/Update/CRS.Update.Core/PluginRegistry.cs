using System.Text.RegularExpressions;

namespace CRS.Update.Core;

/// <summary>Worker side of a plugin: the loaded entry and the storage contract the installer verifies.</summary>
public sealed record WorkerPluginContract(string Assembly, string EntryType, int Schema, string? MigrationEntryType,
    string HostContract = "2.0");

/// <summary>Desktop side of a plugin: the WPF entry assembly and its package schema.</summary>
public sealed record DesktopPluginContract(int Schema, string EntryAssembly);

/// <summary>
/// One first-party plugin. <see cref="Id"/>, <see cref="TagPrefix"/>, <see cref="Channel"/> and
/// <see cref="UpgradeMarker"/> are persisted in installed manifests, release tags and asset names and must never change.
/// </summary>
public sealed record PluginDefinition(string Id, string DisplayName, string TagPrefix, string Channel, string UpgradeMarker,
    WorkerPluginContract? Worker, DesktopPluginContract? Desktop)
{
    public string Tag(string version) => TagPrefix + version;
}

/// <summary>
/// The only list of independently released plugins. Release workflows, discovery, download, the agent, the installer
/// and Desktop all resolve plugin identity here. Adding a Worker plugin changes the Worker core fingerprint,
/// so it ships with a full Worker release.
/// </summary>
public static class PluginRegistry
{
    private static readonly Regex Identifier = new("^[a-z0-9][a-z0-9.-]{0,79}$", RegexOptions.CultureInvariant);

    public static IReadOnlyList<PluginDefinition> All { get; } = Validate(
    [
        new("crs.national-team", "国家队", "plugin-national-team-v", "NationalTeam", "nationalTeamPluginUpgradeFromSha256",
            new("CRS.Plugins.NationalTeam.Jobs.dll", "CRS.Plugins.NationalTeam.Jobs.NationalTeamBackgroundEntry", 2,
                "CRS.Plugins.NationalTeam.Jobs.NationalTeamStorageMigrationEntry"),
            new(2, "CRS.Plugins.NationalTeamWatch.dll")),
        new("crs.xueqiu-watch", "观点追踪", "plugin-xueqiu-watch-v", "XueqiuWatch", "xueqiuPluginUpgradeFromSha256",
            new("CRS.Plugins.XueqiuWatch.Jobs.dll", "CRS.Plugins.XueqiuWatch.Jobs.XueqiuBackgroundEntry", 1, null),
            new(1, "CRS.Plugins.XueqiuWatch.Wpf.dll")),
        new("crs.equity-research", "价值红利选股", "plugin-equity-research-v", "EquityResearch", "equityResearchPluginUpgradeFromSha256",
            new("CRS.Plugins.EquityResearch.Jobs.dll", "CRS.Plugins.EquityResearch.Jobs.EquityResearchBackgroundEntry", 1, null),
            new(1, "CRS.Plugins.EquityResearch.Wpf.dll"))
    ]);

    public static IReadOnlyList<PluginDefinition> WorkerPlugins { get; } = All.Where(x => x.Worker is not null).ToArray();
    public static IReadOnlyList<PluginDefinition> DesktopPlugins { get; } = All.Where(x => x.Desktop is not null).ToArray();
    public static IReadOnlyList<string> UpgradeMarkers { get; } = WorkerPlugins.Select(x => x.UpgradeMarker).ToArray();

    public static PluginDefinition? Find(string? id) => All.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));

    public static PluginDefinition Get(string? id) => Find(id) ?? throw new InvalidDataException("Unknown plugin channel.");

    public static PluginDefinition? FindWorker(string? id) => Find(id) is { Worker: not null } plugin ? plugin : null;

    public static PluginDefinition GetWorker(string? id) => FindWorker(id) ?? throw new InvalidDataException("Unsupported Worker plugin.");

    public static string DisplayName(string? id) => Find(id)?.DisplayName ?? id ?? "插件";

    private static PluginDefinition[] Validate(PluginDefinition[] plugins)
    {
        static void Unique(IEnumerable<string> values, string field)
        {
            var list = values.ToArray();
            if (list.Distinct(StringComparer.Ordinal).Count() != list.Length)
                throw new InvalidDataException("Duplicate plugin " + field + ".");
        }
        if (plugins.Any(x => !Identifier.IsMatch(x.Id) || string.IsNullOrWhiteSpace(x.DisplayName) ||
                !Regex.IsMatch(x.TagPrefix, "^plugin-[a-z0-9-]+-v$") || !Regex.IsMatch(x.Channel, "^[A-Z][A-Za-z0-9]{0,39}$") ||
                !Regex.IsMatch(x.UpgradeMarker, "^[a-z][A-Za-z0-9]{0,79}Sha256$") || (x.Worker is null && x.Desktop is null) ||
                x.Worker is { Schema: < 1 } || x.Desktop is { Schema: < 1 }))
            throw new InvalidDataException("Invalid plugin registration.");
        Unique(plugins.Select(x => x.Id), "ID");
        Unique(plugins.Select(x => x.TagPrefix), "tag prefix");
        Unique(plugins.Select(x => x.Channel), "asset channel");
        Unique(plugins.Select(x => x.UpgradeMarker), "upgrade marker");
        return plugins;
    }
}
