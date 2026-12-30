using System.Net;
using System.Text.Json;
using CRS.Update.Core;

/// <summary>Shared plugin registry, release catalog and compatibility resolver.</summary>
internal static class ReleaseCatalogChecks
{
    private const string Hash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private static readonly string Core = new('C', 64);

    public static async Task<int> RunAsync()
    {
        var passed = 0;
        var national = PluginRegistry.GetWorker("crs.national-team");
        var xueqiu = PluginRegistry.GetWorker("crs.xueqiu-watch");
        var equity = PluginRegistry.GetWorker("crs.equity-research");
        Check(PluginRegistry.WorkerPlugins.Count == 3 && PluginRegistry.DesktopPlugins.Count == 3 &&
            PluginRegistry.UpgradeMarkers.SequenceEqual(["nationalTeamPluginUpgradeFromSha256", "xueqiuPluginUpgradeFromSha256", "equityResearchPluginUpgradeFromSha256"]) &&
            equity is { Channel: "EquityResearch", TagPrefix: "plugin-equity-research-v", Worker.Schema: 1,
                Desktop.EntryAssembly: "CRS.Plugins.EquityResearch.Wpf.dll" } &&
            national.Worker is { Schema: 2, MigrationEntryType: not null } && xueqiu.Worker is { Schema: 1, MigrationEntryType: null } &&
            PluginRegistry.FindWorker("crs.heartbeat") is null && PluginRegistry.DisplayName("crs.national-team") == "国家队",
            "Registry identities changed. Persisted tags, assets and manifest markers must stay stable.");
        Check(WorkerCoreFingerprint.AssetName(national.Channel, "1.0.2", "2.0.13", Hash, null) ==
            "CRS.NationalTeam.Worker-1.0.2-worker-2.0.13-aaaaaaaaaaaa-win-x64.zip", "V1 asset name changed.");
        passed++;

        var baseline = new WorkerPluginBaseline("2.0.13", Hash, Core,
            new Dictionary<string, Version> { [national.Id] = new(1, 0, 0), [xueqiu.Id] = new(1, 0, 0) });
        string V1(string plugin, string version) => WorkerCoreFingerprint.AssetName(plugin, version, "2.0.13", Hash, null);
        string V2(string plugin, string version, string? core = null) => WorkerCoreFingerprint.AssetName(plugin, version, "2.0.13", Hash, core ?? Core);
        string OtherWorker(string plugin, string version) => $"CRS.{plugin}.Worker-{version}-worker-2.0.15-bbbbbbbbbbbb-win-x64.zip";

        // The newest plugin needs a newer Worker. Select the highest compatible lower version and explain why.
        var listing = Listing(true,
            Release("plugin-national-team-v1.0.4", Asset(OtherWorker("NationalTeam", "1.0.4"))),
            Release("plugin-national-team-v1.0.3", Asset(V1("NationalTeam", "1.0.3")), Asset(V2("NationalTeam", "1.0.3"))),
            Release("plugin-national-team-v1.0.2", Asset(V1("NationalTeam", "1.0.2"))),
            Release("plugin-xueqiu-watch-v1.0.5", Asset("CRS.XueqiuWatch.Desktop-1.0.5-wpf-1.0.0-win-x64.zip")));
        var result = WorkerPluginCompatibility.Resolve(national, baseline, listing);
        Check(result is { State: "Available", Reason: PluginCandidateReason.NeedsWorkerUpgrade, Candidate.UsesCore: true } &&
            result.Candidate.Version == new Version(1, 0, 3) && result.Newest == new Version(1, 0, 4),
            "Highest incompatible release must fall back to the highest compatible lower release.");
        Check(WorkerPluginCompatibility.Resolve(xueqiu, baseline, listing) is { State: "Current", Newest: null },
            "A Desktop-only release must not count as a Worker update.");
        passed++;

        // Without a core fingerprint (old manager) only V1 applies; a missing digest is reported, not guessed.
        var old = baseline with { CoreHash = null };
        Check(WorkerPluginCompatibility.Resolve(national, old, listing).Candidate?.Asset.Name == V1("NationalTeam", "1.0.3"),
            "Old clients must keep selecting the full-manifest V1 package.");
        var unverifiable = Listing(true, Release("plugin-national-team-v1.0.6", Asset(V2("NationalTeam", "1.0.6"), digest: null)));
        Check(WorkerPluginCompatibility.Resolve(national, baseline, unverifiable) is
            { State: "Unverifiable", Reason: PluginCandidateReason.MissingDigest, Candidate: null },
            "A package without a digest must be reported as unverifiable.");
        var duplicate = Listing(true, Release("plugin-national-team-v1.0.7", Asset(V2("NationalTeam", "1.0.7")), Asset(V2("NationalTeam", "1.0.7"))));
        Check(WorkerPluginCompatibility.Resolve(national, baseline, duplicate) is { State: "BaselineMismatch", Reason: PluginCandidateReason.DuplicateAsset },
            "Duplicate asset names must be rejected.");
        passed++;

        // Revocation skips the release; incomplete paging never claims "current".
        var revoked = WorkerPluginCompatibility.Resolve(national, baseline, listing, new HashSet<string> { "plugin-national-team-v1.0.3" });
        Check(revoked.Candidate?.Version == new Version(1, 0, 2), "A revoked release must be skipped.");
        Check(WorkerPluginCompatibility.Resolve(national, baseline,
                Listing(true, Release("plugin-national-team-v1.0.3", Asset(V2("NationalTeam", "1.0.3")))),
                new HashSet<string> { "plugin-national-team-v1.0.3" }) is { State: "Revoked", Candidate: null },
            "Revocation of the only candidate must be visible.");
        Check(WorkerPluginCompatibility.Resolve(national, baseline, Listing(false)) is { State: "Unknown" },
            "An incomplete catalog must not report the plugin as current.");
        Check(WorkerPluginCompatibility.Resolve(national, baseline, Listing(true)) is { State: "Current" }, "Empty catalog is current.");
        passed++;

        // The same assets reached by two paths (paged list and single-tag read) give the same decision.
        var json = Json(new[] { ReleaseJson("plugin-national-team-v1.0.3", V2("NationalTeam", "1.0.3")),
            ReleaseJson("plugin-national-team-v1.0.9", V2("NationalTeam", "1.0.9"), prerelease: true),
            ReleaseJson("plugin-national-team-v1.0.8", V2("NationalTeam", "1.0.8"), draft: true),
            ReleaseJson("plugin-national-team-v1.0.5", V2("NationalTeam", "1.0.5"), state: "starter") });
        using var http = new HttpClient(new Pages([json]));
        var read = await ReleaseCatalog.ReadAsync(http, default);
        var paged = WorkerPluginCompatibility.Resolve(national, baseline, read);
        var single = ReleaseCatalog.ReadOne(Json(ReleaseJson("plugin-national-team-v1.0.3", V2("NationalTeam", "1.0.3"))),
            "plugin-national-team-v1.0.3")!;
        var direct = WorkerPluginCompatibility.Resolve(national, baseline, new ReleaseListing([single], true));
        Check(read.Complete && read.Releases.Count == 2 && paged.Candidate?.Version == new Version(1, 0, 3) &&
            paged.Candidate.Asset == direct.Candidate?.Asset && paged.Newest == direct.Newest,
            "Paged and single-tag discovery must yield the same decision; drafts, prereleases and partial uploads are ignored.");
        Check(ReleaseCatalog.ReadOne(Json(ReleaseJson("plugin-national-team-v1.0.3", V2("NationalTeam", "1.0.3"), prerelease: true)),
            "plugin-national-team-v1.0.3") is null, "A single-tag read must also reject prereleases.");
        passed++;

        // Paging and rate limits.
        using var full = new HttpClient(new Pages([Json(Enumerable.Range(0, 2).Select(i => ReleaseJson($"x-{i}", "a")).ToArray())]));
        Check(!(await ReleaseCatalog.ReadAsync(full, default, pageSize: 2, maxPages: 1)).Complete, "A full last page must be incomplete.");
        var reset = DateTimeOffset.UtcNow.AddMinutes(7).ToUnixTimeSeconds();
        using var limited = new HttpClient(new Pages([], HttpStatusCode.Forbidden, reset));
        try
        {
            await ReleaseCatalog.ReadAsync(limited, default);
            throw new Exception("Rate limit accepted.");
        }
        catch (ReleaseCatalogRateLimitedException error)
        {
            Check(error.RetryAfter is { TotalMinutes: > 5 and < 8 }, "Rate-limit reset time was not honored.");
        }
        Check(ReleaseCatalog.DownloadUrl("plugin-national-team-v1.0.3", "a b.zip") ==
            "https://github.com/sword0880/CRSTool/releases/download/plugin-national-team-v1.0.3/a%20b.zip", "Download URL changed.");
        passed++;

        // The publishing side must offer exactly the registered plugins, so release and runtime cannot drift apart.
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "CRS.sln"))) repository = repository.Parent;
        if (repository is not null)
        {
            var ids = PluginRegistry.WorkerPlugins.Select(x => x.Id).Order(StringComparer.Ordinal).ToArray();
            var workflow = File.ReadAllText(Path.Combine(repository.FullName, ".github", "workflows", "plugin-release.yml"));
            var options = System.Text.RegularExpressions.Regex.Match(workflow, @"options:\s*\n((?:\s*-\s*\S+\s*\n)+)").Groups[1].Value
                .Split('\n').Select(x => x.Trim().TrimStart('-').Trim()).Where(x => x.Length > 0).Order(StringComparer.Ordinal).ToArray();
            var script = File.ReadAllText(Path.Combine(repository.FullName, "tools", "background", "New-WorkerPluginRelease.ps1"));
            var allowed = System.Text.RegularExpressions.Regex.Match(script, @"ValidateSet\(([^)]*)\)\]\[string\]\$PluginId").Groups[1].Value
                .Split(',').Select(x => x.Trim().Trim('\'')).Order(StringComparer.Ordinal).ToArray();
            Check(options.SequenceEqual(ids) && allowed.SequenceEqual(ids),
                "Plugin release workflow or packaging script offers plugins that differ from PluginRegistry.");
            passed++;
        }

        Console.WriteLine($"PASS {passed} plugin registry, release catalog, compatibility fallback, revocation and paging checks.");
        return passed;
    }

    private static ReleaseListing Listing(bool complete, params PublishedRelease[] releases) => new(releases, complete);
    private static PublishedRelease Release(string tag, params ReleaseAsset[] assets) => new(tag, assets);
    private static ReleaseAsset Asset(string name, string? digest = Hash) => new(name, 1234, digest);

    private static object ReleaseJson(string tag, string asset, bool prerelease = false, bool draft = false, string state = "uploaded") =>
        new { tag_name = tag, prerelease, draft, assets = new[] { new { name = asset, state, size = 1234, digest = "sha256:" + Hash.ToLowerInvariant() } } };

    private static byte[] Json(object value) => JsonSerializer.SerializeToUtf8Bytes(value);

    private sealed class Pages(byte[][] pages, HttpStatusCode status = HttpStatusCode.OK, long? reset = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(status);
            if (reset is { } value) response.Headers.Add("x-ratelimit-reset", value.ToString());
            var page = int.Parse(request.RequestUri!.Query.Split("&page=")[1]);
            response.Content = new ByteArrayContent(status == HttpStatusCode.OK && page <= pages.Length ? pages[page - 1] : "[]"u8.ToArray());
            return Task.FromResult(response);
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
