using System.Security.Cryptography;
using System.Text.Json;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;

// Only invoked with a freshly allocated, private test data directory.
internal sealed class XueqiuRestartChecks
{
    private readonly Author author = new("9000000998", "升级保留测试作者");
    private string? keyDigest, previousHost, previousPlugin;
    private long revision;
    private int generation;

    internal async Task VerifyAsync(BackgroundPipeClient client, BackgroundResponse health,
        string package, string data, CancellationToken token)
    {
        var version = health.Health!.WorkerVersion;
        using var index = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(package, "trusted-background-plugins.json")));
        var entries = index.RootElement.EnumerateArray().ToArray();
        foreach (var item in entries)
            if (health.Plugins?.SingleOrDefault(p => p.PluginId == item.GetProperty("id").GetString())?.State != "Started")
                throw new Exception("Not all bundled plugins started.");
        var plugin = entries.Single(p => p.GetProperty("id").GetString() == WatchProtocol.PluginId)
            .GetProperty("version").GetString();
        if (!Version.TryParse(version, out var hostVersion) || !Version.TryParse(plugin, out var pluginVersion) ||
            generation == 1 && hostVersion <= Version.Parse(previousHost!) ||
            generation >= 2 && version != previousHost ||
            generation == 2 && pluginVersion <= Version.Parse(previousPlugin!) ||
            generation == 3 && plugin != previousPlugin)
            throw new Exception("Wrong host or plugin generation.");
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(data, "service-key.dpapi"))));
        if (generation == 0)
        {
            keyDigest = digest;
            var saved = await Send(new("author-save", Author: author, ChangeId: Guid.NewGuid()));
            if (saved.Error != null) throw new Exception("Synthetic author save failed.");
            var plan = await client.SendAsync(new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(),
                WorkerProtocol.AddPluginPlan, WatchProtocol.PluginId, WatchProtocol.LeadJobId,
                Cron:"0 15 9 * * ?", Payload:"Paused") { VpnNode="" }, token);
            if (plan.Code is not ("Ok" or "AcceptedNeedsReconcile")) throw new Exception("Paused plan save failed.");
        }
        if (digest != keyDigest || (await Send(new("authors"))).Authors?.Count(a =>
            a.Account == author.Account && a.Name == author.Name && a.Active && !a.Archived) != 1)
            throw new Exception("Key or author changed across restart.");
        await CheckPlanAsync(client, token);
        if (generation > 0)
        {
            var lookup = await Send(new("author-nickname", new(Account:author.Account)), WatchProtocol.LeadJobId);
            if (lookup.Error?.Contains("登录") != true || lookup.Authors != null)
                throw new Exception("Expected signed-out routed lookup rejection.");
        }
        previousHost = version;
        previousPlugin = plugin;
        generation++;
        Console.WriteLine($"PASS restart {generation}: Worker {version}, Xueqiu {plugin}, {entries.Length} plugins, key, author and paused plan.");

        async Task<WatchReply> Send(WatchRequest request, string? job = null)
        {
            var result = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                WorkerProtocol.PrivatePluginData, WatchProtocol.PluginId, JobId:job, Payload:WatchProtocol.Encode(request)), token);
            if (result.Code != "Ok" || result.Payload == null) throw new Exception("Private query failed: " + result.Code);
            return WatchProtocol.Decode<WatchReply>(result.Payload);
        }
    }

    private async Task CheckPlanAsync(BackgroundPipeClient client, CancellationToken token)
    {
        string? cursor = null;
        do
        {
            var page = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                WorkerProtocol.GetPluginPlanOptions, Cursor:cursor), token);
            if (page.Code != "Ok" || page.Jobs == null) throw new Exception("Cannot read plans.");
            var job = page.Jobs.SingleOrDefault(j => j.PluginId == WatchProtocol.PluginId && j.JobId == WatchProtocol.LeadJobId);
            if (job != null)
            {
                if (job.Enabled || job.Revision <= 0 || job.Cron != "0 15 9 * * ?" ||
                    !string.IsNullOrEmpty(job.VpnNode) || generation > 0 && revision != job.Revision)
                    throw new Exception("Paused plan changed.");
                revision = job.Revision;
                return;
            }
            if (string.CompareOrdinal(page.NextCursor, cursor) <= 0) break;
            cursor = page.NextCursor;
        } while (cursor != null);
        throw new Exception("Missing plan.");
    }
}
