using System.Text.Json;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record PortfolioResult(PortfolioLocal Item, PortfolioEvent[] Events, bool Unread, DateTimeOffset Time,
    PortfolioEndpointResult? Blocked = null, PortfolioObservation[]? Observations = null);

internal sealed partial class XueqiuPortfolioApi
{
    private static JsonElement Detail(JsonElement root) =>
        Child(Data(root), "rebalancing") is { ValueKind: JsonValueKind.Object } inner ? inner : Data(root);

    private static DateTimeOffset? When(JsonElement item, string field = "updated_at")
    {
        if (!long.TryParse(ReadIdentifier(item, field), out var n) || n is < 1000000000000 or > 4102444800000) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(n).ToOffset(TimeSpan.FromHours(8));
    }

    private static string Label(JsonElement item, string key, string fallback)
    {
        var text = ReadString(item, key)?.Trim();
        return text is { Length: > 0 and <= 80 } && !text.Any(char.IsControl) ? text : fallback;
    }

    private static PortfolioStock[]? Stocks(JsonElement items, bool targets)
    {
        if (items.GetArrayLength() > 200 || Weights(items, targets) is not { } map) return null;
        var result = new List<PortfolioStock>();
        foreach (var row in items.EnumerateArray())
        {
            var code = ReadString(row, "stock_symbol") ?? ReadString(row, "symbol")!;
            if (code.Length > 32 || code.Any(char.IsControl)) return null;
            decimal? before = null;
            if (targets && TryReadNumber(row, "prev_weight", out var previous) && previous is >= 0 and <= 100)
                before = previous;
            result.Add(new(code, Label(row, "stock_name", code), map[code], before));
        }
        return result.OrderByDescending(x => x.Weight).ThenBy(x => x.Code, StringComparer.Ordinal).ToArray();
    }

    private static PortfolioNav[] ReadNav(JsonElement root, string symbol)
    {
        var series = FindArray(root, "list") ?? FindArray(root, "data");
        if (series == null) return [];
        var matches = series.Value.EnumerateArray().Where(x => ReadString(x, "symbol") == symbol).ToArray();
        if (matches.Length != 1 || FindArray(matches[0], "list") is not { } points) return [];
        var days = new SortedDictionary<DateOnly, decimal>();
        foreach (var point in points.EnumerateArray())
        {
            if (When(point, "time") is not { } day || !TryReadNumber(point, "value", out var value) || value <= 0) continue;
            days[DateOnly.FromDateTime(day.DateTime)] = value;
        }
        return days.Select(x => new PortfolioNav(x.Key, x.Value)).ToArray();
    }

    internal async Task<PortfolioResult> SyncAsync(PortfolioLocal item, CancellationToken token)
    {
        var header = item.Header;
        var symbol = PortfolioCommand.Normalize(header.Symbol);
        var now = WatchProtocol.BeijingNow;
        var preview = header.State == "待预览";
        if (item.RequestedDetail != null && item.DetailTime != null)
            return await VerifyDetailAsync(item, token);
        if (item.Backfill && !item.ForceForward && item.ForwardPage == 1 && !item.Baseline &&
            item.Cube != null && item.LastForward > now.AddMinutes(-30))
            return await BackfillAsync(item, token);
        PortfolioEndpointResult? blocked = null;
        string? error = null;
        async Task<JsonElement?> Get(string name, string relative)
        {
            if (blocked != null) return null;
            var (endpoint, body) = await ReadJsonPayloadAsync(name, new Uri(ApiRoot, relative), token);
            if (endpoint.State == "PASS" && body.HasValue) return Data(body.Value);
            if (endpoint.State == "BLOCKED") blocked = endpoint;
            error = $"{name} 读取失败（HTTP {endpoint.HttpStatus} {endpoint.BusinessCode}）{endpoint.Detail}";
            return null;
        }

        PortfolioResult Fail(string reason)
        {
            var failed = header with { Issue = error ?? reason, Due = preview ? null : now.AddMinutes(30) };
            return new(item with { Header = failed }, [], false, WatchProtocol.BeijingNow, blocked);
        }

        // 先锁定组合身份，后续响应均按此组合校验。旧数据不因权限、身份或格式变化而被清空。
        if (await Get("组合资料", $"cubes/show.json?symbol={symbol}") is not { } info ||
            ReadString(info, "symbol") != symbol || ReadIdentifier(info, "owner_id") is not { Length: > 0 } owner ||
            !owner.All(char.IsAsciiDigit) || owner.All(c => c == '0') || ReadIdentifier(info, "id") is not { Length: > 0 } cube ||
            item.Owner != null && item.Owner != owner || item.Cube != null && item.Cube != cube)
            return Fail("组合代码或主理人无法核对。");

        var who = Child(info, "owner");
        if (ReadIdentifier(who, "id") is { } whoId && owner != whoId) return Fail("主理人信息冲突。");
        if (await Get("当前持仓", $"cubes/rebalancing/current.json?cube_symbol={symbol}") is not { } current ||
            !BelongsTo(current, symbol)) return Fail("当前持仓不属于此组合。");
        var rb = Child(current, "last_rb");
        if (ReadIdentifier(rb, "cube_id") != cube || !BelongsTo(rb, symbol) ||
            FindArray(rb, "holdings") is not { } rows || Stocks(rows, false) is not { } holdings ||
            !TryReadNumber(rb, "cash", out var cash) || cash is < 0 or > 100 ||
            Math.Abs(holdings.Sum(x => x.Weight ?? 0m) + cash - 100m) > (holdings.Length + 1) * 0.01m)
            return Fail("持仓字段或权重合计无法核对，已保留上次数据。");

        var nav = item.Snapshot?.Nav ?? [];
        var navRead = item.NavRead;
        var issues = new List<string>();
        var events = new List<PortfolioEvent>();
        var allIds = new HashSet<string>(StringComparer.Ordinal);
        var next = item;
        var page = item.ForwardPage;
        var anchor = item.ForwardAnchor;
        var forwardHead = item.PendingHead;
        var complete = false;
        var linked = false;
        var valid = true;
        var total = 0;
        var lastPage = 0;
        // 每轮最多两页。断点重读上一页并验证锚点，页漂移不能仅靠页码跳过记录。
        for (var n = 0; n < 2; n++)
        {
            var number = page > 1 ? page - 1 + n : 1 + n;
            if (await Get("HistoryPage" + number, $"cubes/rebalancing/history.json?cube_symbol={symbol}&page={number}&count=20") is not { } result ||
                FindArray(result, "list") is not { } list || !BelongsTo(result, symbol) ||
                ReadInteger(result, "page") is { } actualPage && actualPage != number)
            {
                valid = false;
                break;
            }
            var count = ReadInteger(result, "totalCount") ?? ReadInteger(result, "total_count") ?? ReadInteger(result, "total");
            var max = ReadInteger(result, "maxPage");
            if (count < 0 || max < number && count != 0 || list.GetArrayLength() > 20 ||
                count is { } size && list.GetArrayLength() != Math.Clamp(size - (number - 1) * 20, 0, 20))
            {
                valid = false;
                break;
            }
            if (n > 0 && count != null && count != total) { valid = false; break; }
            total = count ?? -1;
            var ids = new List<string>();
            foreach (var row in list.EnumerateArray())
            {
                if (Key(row) is not { } id || ReadIdentifier(row, "cube_id") != cube || !BelongsTo(row, symbol) ||
                    When(row) is not { } time || ReadString(row, "status") is not { Length: > 0 } status || !allIds.Add(id))
                {
                    valid = false;
                    break;
                }
                ids.Add(id);
                if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase)) continue;
                var changes = FindArray(row, "rebalancing_histories") is { } lines ? Stocks(lines, true) : null;
                events.Add(new(id, time, changes ?? []));
            }
            if (!valid || n == 0 && anchor != null && !ids.Contains(anchor)) { valid = false; break; }
            if (number == 1) forwardHead = ids.FirstOrDefault();
            lastPage = number;
            anchor = ids.LastOrDefault();
            linked |= item.Head == null || ids.Contains(item.Head);
            complete = count == 0 && ids.Count == 0 ||
                ids.Count > 0 && (max == number || count is > 0 && number * 20 >= count) &&
                (count == null || count == (number - 1) * 20 + ids.Count);
            if (complete || linked) break;
            if (ids.Count < 20) { valid = false; break; }
        }
        if (blocked != null) return Fail("组合访问受限。");
        if (!valid)
        {
            issues.Add(error ?? "历史分页、身份或锚点异常，等待重新核对。");
            events.Clear();
            next = next with { ForwardPage = 1, ForwardAnchor = null, PendingHead = null };
        }
        else if (item.Head == null)
        {
            next = next with { BackPage = lastPage + 1, BackAnchor = anchor, Finished = complete,
                Backfill = item.Backfill, Head = forwardHead, Baseline = false };
        }
        else if (linked)
        {
            next = next with { Head = forwardHead, ForwardPage = 1, ForwardAnchor = null, PendingHead = null, Baseline = false };
        }
        else
        {
            issues.Add("最近调仓尚未衔接，暂不标记未读。");
            next = next with { ForwardPage = complete ? 1 : lastPage + 1, ForwardAnchor = complete ? null : anchor,
                PendingHead = complete ? null : forwardHead };
        }

        // 历史列表仅用于事件摘要，明细按事件 ID 和组合 ID 双重核对，失败时不冒充完整持仓。
        if (events.OrderByDescending(x => x.Time).FirstOrDefault() is { } newest &&
            (item.Header.Latest == null || newest.Time > item.Header.Latest ||
             newest.Time == item.Header.Latest && item.VerifiedLatest != newest.Id))
        {
            var response = await Get("调仓详情", $"cubes/rebalancing/show_origin.json?rb_id={newest.Id}&cube_symbol={symbol}");
            if (blocked != null) return Fail("详情访问受限。");
            var detail = response.HasValue ? Detail(response.Value) : default;
            if (Key(detail) == newest.Id && ReadIdentifier(detail, "cube_id") == cube && BelongsTo(detail, symbol) &&
                FindArray(detail, "rebalancing_histories") is { } details && Stocks(details, true) is { Length: > 0 } verified)
            {
                events[events.IndexOf(newest)] = newest with { Rows = verified, HasDetail = true };
                next = next with { VerifiedLatest = newest.Id };
            }
            else issues.Add(error ?? "最新调仓详情未能核对，仅展示列表摘要。");
        }

        if (navRead == null || navRead.Value.Date < now.Date)
        {
            var daily = await Get("净值", $"cubes/nav_daily/all.json?cube_symbol={symbol}");
            if (blocked != null) return Fail("净值访问受限。");
            if (daily is { } payload && ReadNav(payload, symbol) is { Length: > 0 } points)
            {
                nav = points;
                navRead = now;
            }
            else issues.Add(error ?? "净值序列暂不可用。");
        }
        now = WatchProtocol.BeijingNow;
        var snapshot = new PortfolioSnapshot(holdings, cash, When(rb), nav, Key(rb));
        var coverage = header.History != null ? header.Coverage : valid ? $"已读至第 {next.BackPage - 1} 页" + (total >= 0 ? $" · 接口共 {total} 条（含非成功）" : "") +
            (next.Finished ? " · 已到分页终点" : " · 更早历史待补") : header.Coverage;
        var updated = header with { Name = Label(info, "name", symbol), Manager = Label(who, "screen_name", "未提供主理人名称"),
            State = preview ? "预览" : "跟踪中", Synced = now, Issue = issues.Count > 0 ? string.Join(" ", issues) : null,
            Due = preview ? null : now.AddMinutes(next.Backfill || next.ForwardPage > 1 ? 2 : 30), Coverage = coverage };
        next = next with { Header = updated, Owner = owner, Cube = cube, Snapshot = snapshot, NavRead = navRead,
            ForceForward = false, LastForward = !valid ? item.LastForward : now };
        return new(next, events.ToArray(), valid && linked && !item.Baseline, now);
    }
}
