using System.Globalization;
using System.Text.Json;
using CRS.Common.Net;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

/// <summary>
/// 管理员 P0 探测：按研究数据集的同一白名单请求一次，只返回字段结构和少量样本值。
/// 不保存响应、不写日志。样本值只取公开行情字段，长度截断，避免回传整份数据。
/// </summary>
public sealed partial class FinancialDataService
{
    private const int ProbeMaxBytes = 4 * 1024 * 1024;
    private const int MaxProbeFields = 80;

    public async Task<FinancialDatasetProbeReport> ProbeDatasetAsync(FinancialDatasetRequest request, CancellationToken token)
    {
        if (request.Version != FinancialDatasetRequest.CurrentVersion) return new("UnsupportedVersion");
        if (request.Dataset == "hk-fundamentals") return await HongKongProbeAsync(request, token);
        var dump = request.Dataset is "daily-k" or "daily-k-10d" or "adjustment-factors";
        if (dump && request.Tag == "stage") return await StageProbeAsync(request, token);
        var path = dump ? (request.Codes is { Count: 0 } && request.Tag is null ? DumpRoutes[request.Dataset] : null) : DatasetPath(request);
        if (path is null) return new("InvalidRequest");
        var reply = await FetchPathAsync("settings", path, token, ProbeMaxBytes);
        if (reply.Status != "Ok") return new(reply.Status);
        var body = reply.Response!;
        try
        {
            using var json = JsonDocument.Parse(body);
            var data = json.RootElement.GetProperty("data");
            var fields = new Dictionary<string, FieldStats>(StringComparer.Ordinal);
            var records = 0;
            string? linkHost = null; string? linkExpiry = null;
            if (dump && data.ValueKind == JsonValueKind.Object)
            {
                // 预签名链接本身可在有效期内下载，只回传主机名和过期时间，不回传完整 URL。
                if (data.TryGetProperty("presigned_url", out var url) && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var parsed))
                    linkHost = parsed.IdnHost;
                if (data.TryGetProperty("presigned_url_expires_at", out var at)) linkExpiry = Clip(at.GetString());
            }
            else
            {
                foreach (var row in Rows(data))
                {
                    records++;
                    foreach (var property in row.EnumerateObject())
                    {
                        if (!fields.TryGetValue(property.Name, out var stats))
                        {
                            if (fields.Count >= MaxProbeFields || !SafeName(property.Name)) continue;
                            fields[property.Name] = stats = new();
                        }
                        stats.Add(property.Value);
                    }
                }
            }
            var topLevel = data.ValueKind == JsonValueKind.Object
                ? data.EnumerateObject().Select(x => x.Name).Where(SafeName).Take(MaxProbeFields).ToArray() : [];
            return new("Ok", body.Length, records, data.ValueKind.ToString(), topLevel,
                fields.Select(x => x.Value.Report(x.Key)).ToArray(), linkHost, linkExpiry);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new("InvalidResponse", body.Length);
        }
    }

    /// <summary>
    /// P0 下载小型全市场文件到研究插件目录，供管理员离线核对 Parquet 结构。
    /// 管道处理期限只有 24 秒，10 年日线 daily-k 不在此处下载，由插件任务取得。
    /// </summary>
    private async Task<FinancialDatasetProbeReport> StageProbeAsync(FinancialDatasetRequest request, CancellationToken token)
    {
        if (request.Dataset == "daily-k" || request.Codes is not { Count: 0 } || request.Report is not null || request.Period is not null ||
            request.Limit is not null || request.Offset is not null) return new("InvalidRequest");
        if (dataRoot is null) return new("Unavailable");
        var staged = await StageDumpAsync("settings", Path.Combine(dataRoot, "plugins", ResearchPluginId), new(FinancialDumpRequest.CurrentVersion, request.Dataset), token);
        return new(staged.Status, StagedFile: staged.FileName, StagedSha256: staged.Sha256, StagedBytes: staged.Length);
    }

    /// <summary>港股年报字段探测：字段为“编号:英文名”，样本为最近几期的值；分红按投影后的字段统计。</summary>
    private async Task<FinancialDatasetProbeReport> HongKongProbeAsync(FinancialDatasetRequest request, CancellationToken token)
    {
        var reply = await HongKongFundamentalsAsync(request, token);
        if (reply.Status != "Ok") return new(reply.Status);
        using var json = JsonDocument.Parse(reply.Response!);
        var rows = json.RootElement.EnumerateArray().ToArray();
        if (request.Tag == "dividends")
        {
            var stats = new Dictionary<string, FieldStats>(StringComparer.Ordinal);
            foreach (var row in rows)
                foreach (var p in row.EnumerateObject())
                {
                    if (!stats.TryGetValue(p.Name, out var s)) stats[p.Name] = s = new();
                    s.Add(p.Value);
                }
            return new("Ok", reply.Response!.Length, rows.Length, "Array", [], stats.Select(x => x.Value.Report(x.Key)).ToArray());
        }
        var fields = new Dictionary<string, FieldStats>(StringComparer.Ordinal);
        foreach (var report in rows)
            foreach (var item in report.GetProperty("Items").EnumerateArray())
            {
                var name = item.GetProperty("Id").GetInt32().ToString(CultureInfo.InvariantCulture) + ":" +
                    (item.GetProperty("Name").GetString() ?? "") + (item.GetProperty("Percent").GetBoolean() ? " %" : "");
                if (!fields.TryGetValue(name, out var s)) { if (fields.Count >= 200) continue; fields[name] = s = new(); }
                s.Add(item.GetProperty("Value"));
            }
        var heads = rows.Select(r => string.Join("|", r.GetProperty("Year").ToString(), r.GetProperty("Currency").ToString(),
            r.GetProperty("Structure").ToString(), r.GetProperty("Standards").ToString(), r.GetProperty("Auditor").ToString())).ToArray();
        return new("Ok", reply.Response!.Length, rows.Length, "Array", heads, fields.Select(x => x.Value.Report(x.Key)).ToArray());
    }

    /// <summary>识别常见的 item[] 与批量返回的 item[].item[] 两层结构。</summary>
    private static IEnumerable<JsonElement> Rows(JsonElement data)
    {
        IEnumerable<JsonElement> items = data.ValueKind switch
        {
            JsonValueKind.Array => data.EnumerateArray(),
            JsonValueKind.Object when data.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Array => item.EnumerateArray(),
            JsonValueKind.Object when data.TryGetProperty("abilities", out var a) && a.ValueKind == JsonValueKind.Array =>
                a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("indicators", out var i) && i.ValueKind == JsonValueKind.Array)
                    .SelectMany(x => x.GetProperty("indicators").EnumerateArray()),
            _ => []
        };
        foreach (var row in items)
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            if (row.TryGetProperty("item", out var nested) && nested.ValueKind == JsonValueKind.Array)
            {
                foreach (var inner in nested.EnumerateArray()) if (inner.ValueKind == JsonValueKind.Object) yield return inner;
            }
            else yield return row;
        }
    }

    private static bool SafeName(string name) => name.Length is > 0 and <= 60 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static string? Clip(string? value) => value is null ? null : value.Length <= 40 ? value : value[..40];

    private sealed class FieldStats
    {
        private readonly HashSet<string> kinds = new(StringComparer.Ordinal);
        private readonly List<string> samples = [];
        private int count, nulls;
        public void Add(JsonElement value)
        {
            count++;
            kinds.Add(value.ValueKind.ToString());
            if (value.ValueKind == JsonValueKind.Null) { nulls++; return; }
            if (samples.Count >= 3) return;
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => null
            };
            if (Clip(text) is { } sample && !samples.Contains(sample)) samples.Add(sample);
        }
        public FinancialDatasetProbeField Report(string name) =>
            new(name, kinds.Order(StringComparer.Ordinal).ToArray(), count, nulls, samples.ToArray());
    }
}
