using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class XueqiuPortfolioApi
{
    // 旧版只记页码，无法证明所有状态的唯一数。从第一页核对，沿用已保存的成功事件。
    private async Task<PortfolioResult> BackfillAsync(PortfolioLocal item, CancellationToken token)
    {
        var h = item.Header;
        var symbol = PortfolioCommand.Normalize(h.Symbol);
        var prior = h.History;
        var size = item.ArchiveSize;
        var restart = size == 0 || prior == null;
        var page = restart ? 1 : item.BackPage - 1;
        var anchor = restart ? null : item.BackAnchor;
        var total = restart ? -1 : prior!.Total;
        var successful = restart ? 0 : prior!.Successful;
        var earliest = restart ? null : prior!.Earliest;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var observations = new List<PortfolioObservation>();
        var events = new List<PortfolioEvent>();
        var scanned = restart ? 0 : prior!.Scanned;
        PortfolioResult Fail(string problem, PortfolioEndpointResult? error = null)
        {
            var time = WatchProtocol.BeijingNow;
            var reset = error == null;
            var updated = h with { Issue = problem, Due = time.AddMinutes(reset ? 2 : 30) };
            return new(item with { Header = updated, ArchiveSize = reset ? 0 : size }, [], false, time,
                error?.State == "BLOCKED" ? error : null);
        }

        // 以实际页容量计算位置，重读前一页，下次从页末锚点继续。每次最多两个 GET。
        for (int n = 0; n < 2; n++)
        {
            var number = page + n;
            // 与已验证的首页及探测器一致，部分账号会拒绝大页请求。
            const int requested = 20;
            var address = new Uri(ApiRoot, $"cubes/rebalancing/history.json?cube_symbol={symbol}&page={number}&count={requested}");
            var (endpoint, raw) = await ReadJsonPayloadAsync("HistoryPage" + number, address, token);
            if (endpoint.State != "PASS" || raw == null)
                return Fail($"补采第 {number} 页失败（HTTP {endpoint.HttpStatus}，业务码 {endpoint.BusinessCode}），已保留上次进度。{endpoint.Detail}", endpoint);
            var root = Data(raw.Value);
            if (!BelongsTo(root, symbol) || FindArray(root, "list") is not { } list ||
                ReadInteger(root, "page") != number) return Fail("组合或页码不符，需重新核对历史。");
            var count = ReadInteger(root, "totalCount") ?? ReadInteger(root, "total_count") ?? ReadInteger(root, "total");
            if (count is null or < 0 || total >= 0 && total != count)
                return Fail("历史总数变化或缺失，将从第一页重新核对。");
            total = count.Value;
            int length = list.GetArrayLength();
            if (size == 0) size = length == 0 ? requested : length;
            if (length > requested || size > requested || (long)(number - 1) * size + length > total ||
                length != Math.Clamp(total - (number - 1) * size, 0, size) ||
                ReadInteger(root, "maxPage") is { } max && total > 0 && max != (total - 1) / size + 1)
                return Fail($"历史第 {number} 页容量与总数不一致，未推进进度。");
            var overlap = !restart && n == 0;
            string? last = null;
            foreach (var row in list.EnumerateArray())
            {
                if (Key(row) is not { } id || !ids.Add(id) || ReadIdentifier(row, "cube_id") != item.Cube ||
                    !BelongsTo(row, symbol) || ReadString(row, "status") is not { Length: > 0 and <= 40 } status ||
                    status.Any(char.IsControl) || (When(row) ?? (status.Equals("success", StringComparison.OrdinalIgnoreCase) ? null : When(row, "created_at"))) is not { } stamp)
                    return Fail($"第 {number} 页存在重复、身份冲突或时间与状态异常。");
                last = id;
                if (overlap) continue;
                status = status.ToLowerInvariant();
                observations.Add(new(id, status, stamp));
                if (earliest == null || stamp < earliest) earliest = stamp;
                scanned++;
                if (status != "success") continue;
                successful++;
                var lines = FindArray(row, "rebalancing_histories");
                events.Add(new(id, stamp, lines is { } data ? Stocks(data, true) ?? [] : []));
            }
            if (overlap && (anchor == null || anchor != last || scanned != number * size))
                return Fail("历史分页锚点已变化，重新核对。");
            anchor = last;
            if (scanned == total) break;
        }
        var now = WatchProtocol.BeijingNow;
        var complete = scanned == total;
        var stats = new PortfolioHistoryStats(total, scanned, successful, earliest, now, complete);
        var coverage = $"历史已核对 {scanned} / {total} 条 · 成功 {successful} · 其他 {scanned - successful} · " +
            (complete ? "已到分页终点" : "补采中");
        var header = h with { Coverage = coverage, History = stats, Issue = null,
            Due = complete ? item.LastForward!.Value.AddMinutes(30) : now.AddMinutes(2) };
        var next = item with { Header = header, Backfill = !complete, Finished = complete,
            BackPage = (scanned + size - 1) / size + 1, BackAnchor = anchor, ArchiveSize = size };
        return new(next, events.ToArray(), false, now, Observations: observations.ToArray());
    }

    private async Task<PortfolioResult> VerifyDetailAsync(PortfolioLocal item, CancellationToken token)
    {
        var symbol = PortfolioCommand.Normalize(item.Header.Symbol);
        var id = Uri.EscapeDataString(item.RequestedDetail!);
        var address = new Uri(ApiRoot, $"cubes/rebalancing/show_origin.json?rb_id={id}&cube_symbol={symbol}");
        var (endpoint, raw) = await ReadJsonPayloadAsync("历史调仓明细", address, token);
        var now = WatchProtocol.BeijingNow;
        var next = item with { RequestedDetail = null, DetailTime = null, Header = item.Header with {
            Due = item.Backfill ? now.AddMinutes(2) : item.LastForward?.AddMinutes(30) ?? now, Issue = null } };
        var detail = raw == null ? default : Detail(raw.Value);
        if (endpoint.State != "PASS" || Key(detail) != item.RequestedDetail || item.Cube == null ||
            ReadIdentifier(detail, "cube_id") != item.Cube || !BelongsTo(detail, symbol) ||
            FindArray(detail, "rebalancing_histories") is not { } rows || Stocks(rows, true) is not { Length: > 0 } lines)
            return new(next with { Header = next.Header with { Issue = "调仓明细未能核对，原记录已保留。" } },
                [], false, now, endpoint.State == "BLOCKED" ? endpoint : null);
        return new(next, [new(item.RequestedDetail!, item.DetailTime!.Value, lines, HasDetail: true)], false, now);
    }
}
