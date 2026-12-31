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
        audit.Remove("coreAssembly");
        audit.Remove("version");
        fields[nameof(result.SnapshotJson)] = audit;
        Capture(key, new { fields, result.Trust });
    }

    private static void Capture(string key, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        Outputs.Add(key, Convert.ToHexString(SHA256.HashData(bytes)));
        File.WriteAllBytes(Path.Combine("artifacts/core-trust/after", key.Replace('/', '_') + ".json"), bytes);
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
