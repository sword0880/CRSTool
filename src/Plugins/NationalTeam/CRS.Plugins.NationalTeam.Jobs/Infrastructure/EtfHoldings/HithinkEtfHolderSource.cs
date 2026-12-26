using System.Text.Json;
using CRS.Timing;
using CRS.Plugins.NationalTeamWatch.Domain;

namespace CRS.Plugins.NationalTeamWatch.Infrastructure;

public static class HithinkEtfHolderSource
{
    public static HithinkHolderCheck Compare(EtfKey key, DateTimeOffset capturedAt, byte[] response, IReadOnlyList<NamedEtfHolding> reviewed)
    {
        using var json = JsonDocument.Parse(response);
        var root = json.RootElement;
        if (root.GetProperty("code").GetInt32() != 0) throw new InvalidDataException("Holder source unsuccessful.");
        var requestId = root.GetProperty("request_id").GetString();
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 200) throw new InvalidDataException("Holder request id invalid.");
        var verified = reviewed.Where(x => x.Market == key.Market && x.Ticker == key.Ticker && x.OriginalConfirmed && x.IndependentOwnershipConfirmed).ToArray();
        var rows = new List<HithinkHolderRow>();
        foreach (var item in root.GetProperty("data").GetProperty("item").EnumerateArray())
        {
            var rank = item.GetProperty("rank").GetInt32();
            var name = item.GetProperty("holder_name").GetString()?.Trim();
            var report = ReadDate(item.GetProperty("report_date_ms").GetInt64());
            var publish = ReadDate(item.GetProperty("publish_date_ms").GetInt64());
            var shares = NullableNumber(item.GetProperty("hold_share"));
            var percent = NullableNumber(item.GetProperty("hold_rate_pct"));
            if (rank is < 1 or > 10 || string.IsNullOrWhiteSpace(name) || name.Length > 300 || shares < 0 || percent is < 0 or > 100 || publish < report || publish > DateOnly.FromDateTime(capturedAt.DateTime))
                throw new InvalidDataException("Holder row invalid.");
            var matches = verified.Where(x => x.HoldingAsOf == report && string.Equals(x.Account.Trim(), name, StringComparison.Ordinal)).ToArray();
            decimal? local = matches.Length == 1 ? matches[0].Shares : null;
            var state = matches.Length > 1 ? "账户有多条核验记录" : local is null ? "同报告期无已核验账户" : shares is null ? "同花顺份额缺失" : shares == local ? "份额一致" : "份额差异";
            rows.Add(new(rank, name, report, publish, shares, percent, local, state));
        }
        if (rows.Count > 10 || rows.Select(x => x.Rank).Distinct().Count() != rows.Count) throw new InvalidDataException("Holder ranks invalid.");
        var absent = verified.Where(x => rows.Any(row => row.ReportDate == x.HoldingAsOf) && !rows.Any(row => row.ReportDate == x.HoldingAsOf && row.Name == x.Account.Trim()))
            .Select(x => $"{x.HoldingAsOf:yyyy-MM-dd} {x.Account}").Distinct().ToArray();
        return new(key, capturedAt, requestId, rows.OrderBy(x => x.Rank).ToArray(), absent);
    }

    // 独立发布也可针对旧版 Worker 的 Common 构建，仅使用其已有的时间接口。
    private static DateOnly ReadDate(long value) =>
        DateOnly.FromDateTime(BeijingClock.Normalize(DateTimeOffset.FromUnixTimeMilliseconds(value)).DateTime);

    private static decimal? NullableNumber(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetDecimal();
}
