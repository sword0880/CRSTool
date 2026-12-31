using CRS.Application;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static partial class CoreAmountChecks
{
    private static readonly Dictionary<string, string> Outputs = new();

    private static void CaptureResult(string key, CalculationResult result)
    {
        // 隔离运行身份、构建信息及随其变化的封印。保留完整输入、摘要、审计业务字段和实际使用资格。
        var fields = JsonSerializer.SerializeToNode(result)!.AsObject();
        fields.Remove(nameof(result.SnapshotId));
        fields.Remove(nameof(result.EvidenceSeal));
        var audit = JsonNode.Parse(result.SnapshotJson)!.AsObject();
        audit.Remove("SnapshotId");
        if (result.ParentSnapshotId is not null)
        {
            fields.Remove("ParentSnapshotId");
            audit.Remove("parentSnapshotId");
        }
        audit.Remove("coreAssembly");
        audit.Remove("version");
        fields[nameof(result.SnapshotJson)] = audit;
        Capture(key, new { fields, result.Trust });
    }

    private static void CaptureAggregate(string key, CalculationResult result, CalculationResult[] sources)
    {
        // 先核对真实父任务及其排序，再将随机编号映射为用例内稳定的来源序号。
        var fields = JsonSerializer.SerializeToNode(result)!.AsObject();
        var audit = JsonNode.Parse(result.SnapshotJson)!.AsObject();
        Equal(result.SnapshotId, audit["SnapshotId"]!.GetValue<string>(), "汇总任务编号");
        var sorted = sources.OrderBy(s => s.SnapshotId, StringComparer.Ordinal).ToArray();
        var parents = audit["parentSnapshotIds"]!.AsArray();
        var links = fields["AggregationSources"]!.AsArray();
        Equal(sorted.Length, parents.Count, "审计父任务数量");
        Equal(sorted.Length, links.Count, "来源任务数量");
        Equal(links.ToJsonString(), audit["aggregationSources"]!.ToJsonString(), "汇总底稿来源");
        var normalized = new JsonNode[sources.Length];
        for (var i = 0; i < sorted.Length; i++)
        {
            var source = sorted[i];
            Equal(source.SnapshotId, parents[i]!.GetValue<string>(), "审计父任务顺序");
            var link = links[i]!.DeepClone();
            Equal(source.SnapshotId, link["SnapshotId"]!.GetValue<string>(), "汇总来源顺序");
            var index = Array.IndexOf(sources, source);
            link["SnapshotId"] = $"source-{index}";
            normalized[index] = link;
        }
        fields["AggregationSources"] = new JsonArray(normalized);
        fields.Remove("SnapshotId");
        audit.Remove("SnapshotId");
        audit.Remove("createdUtc");
        audit.Remove("parentSnapshotIds");
        audit.Remove("aggregationSources");
        fields["SnapshotJson"] = audit;
        Capture(key, new { fields, result.Trust });
    }

    private static void Capture(string key, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        Outputs.Add(key, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static void CheckFrozenOutputs()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "core-amounts-v1", "frozen-v4.json");
        var baseline = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        Equal(baseline.Count, Outputs.Count, "冻结输出数量");
        foreach (var (key, digest) in baseline)
            Equal(digest, Outputs[key], $"冻结输出 {key}");
        Console.WriteLine($"重构前冻结输出逐项一致 {baseline.Count}/{baseline.Count}。");
    }
}
