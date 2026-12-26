using CRS.Plugins.XueqiuWatch.Core;
using Microsoft.Data.Sqlite;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record PortfolioLocal(PortfolioHeader Header, string? Owner = null,
    PortfolioSnapshot? Snapshot = null, int BackPage = 1, string? BackAnchor = null, bool Backfill = false,
    bool Finished = false, string? Head = null, bool Baseline = true, DateTimeOffset? NavRead = null,
    int ForwardPage = 1, string? ForwardAnchor = null, string? PendingHead = null,
    string? Cube = null, string? VerifiedLatest = null, DateTimeOffset? LastForward = null,
    int ArchiveSize = 0, string? RequestedDetail = null, DateTimeOffset? DetailTime = null,
    bool ForceForward = false, int DeferredUnread = 0, DateTimeOffset? PreviousLatest = null);

internal sealed partial class WatchStore
{
    // 与 collection_frequency 一样仅增表，保留 v26 读取与旧版本回滚能力。
    private void InitializePortfolios()
    {
        using var tx = db.BeginTransaction();
        Execute("""
            CREATE TABLE IF NOT EXISTS portfolio(
                account TEXT NOT NULL, symbol TEXT NOT NULL, body TEXT NOT NULL,
                PRIMARY KEY(account,symbol));
            CREATE TABLE IF NOT EXISTS portfolio_event(
                account TEXT NOT NULL, symbol TEXT NOT NULL, id TEXT NOT NULL, stamp INTEGER NOT NULL,
                body TEXT NOT NULL, PRIMARY KEY(account,symbol,id),
                FOREIGN KEY(account,symbol) REFERENCES portfolio(account,symbol) ON DELETE CASCADE);
            CREATE INDEX IF NOT EXISTS portfolio_time ON portfolio_event(account,symbol,stamp DESC,id DESC);
            CREATE TABLE IF NOT EXISTS portfolio_history(
                account TEXT NOT NULL, symbol TEXT NOT NULL, id TEXT NOT NULL, status TEXT NOT NULL, stamp INTEGER NOT NULL,
                PRIMARY KEY(account,symbol,id),
                FOREIGN KEY(account,symbol) REFERENCES portfolio(account,symbol) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS portfolio_draft(
                account TEXT NOT NULL, symbol TEXT NOT NULL, id TEXT NOT NULL, body TEXT NOT NULL,
                PRIMARY KEY(account,symbol,id),
                FOREIGN KEY(account,symbol,id) REFERENCES portfolio_event(account,symbol,id) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS portfolio_nav(
                account TEXT NOT NULL, symbol TEXT NOT NULL, series TEXT NOT NULL,
                PRIMARY KEY(account,symbol),
                FOREIGN KEY(account,symbol) REFERENCES portfolio(account,symbol) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS portfolio_snapshot(
                account TEXT NOT NULL, symbol TEXT NOT NULL, observed INTEGER NOT NULL, body TEXT NOT NULL,
                PRIMARY KEY(account,symbol,observed),
                FOREIGN KEY(account,symbol) REFERENCES portfolio(account,symbol) ON DELETE CASCADE);
            """, tx);
        tx.Commit();
    }

    internal static string? PortfolioAccount(string? cookie) => cookie?.Split(';', StringSplitOptions.TrimEntries)
        .FirstOrDefault(x => x.StartsWith("u=", StringComparison.Ordinal))?[2..];

    internal PortfolioLocal? GetPortfolio(string account, string symbol)
    {
        var body = Scalar("SELECT body FROM portfolio WHERE account=$a AND symbol=$s", null,
            ("$a", account), ("$s", symbol)) as string;
        return body == null ? null : WatchProtocol.Decode<PortfolioLocal>(body);
    }

    private IEnumerable<PortfolioLocal> Portfolios(string account)
    {
        using var command = Command("SELECT body FROM portfolio WHERE account=$a", null, ("$a", account));
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return WatchProtocol.Decode<PortfolioLocal>(reader.GetString(0));
    }

    private void PutPortfolio(string account, PortfolioLocal item, SqliteTransaction? tx = null) =>
        Execute("""
            INSERT INTO portfolio VALUES($a,$s,$b)
            ON CONFLICT(account,symbol) DO UPDATE SET body=excluded.body
            """, tx, ("$a", account), ("$s", item.Header.Symbol), ("$b", WatchProtocol.Encode(item)));

    internal PortfolioLocal? NextPortfolio(string account, DateTimeOffset now) =>
        Portfolios(account).Where(p => p.Header.State is "跟踪中" or "待预览" &&
            (p.Header.Queued || p.Header.Due <= now))
            .OrderByDescending(p => p.Header.Queued).ThenBy(p => p.Header.Due).FirstOrDefault();

    private WatchReply PortfolioAccess(PortfolioCommand? command)
    {
        if (command == null || command.Offset < 0 || command.Search?.Length > 100)
            throw new ArgumentException("组合查询条件无效。");
        var account = PortfolioAccount(ReadLoginCookie());
        if (account == null) throw new ArgumentException("请先保存雪球登录会话。");
        var now = WatchProtocol.BeijingNow;
        var pause = ReadEndpointPause(XueqiuEndpoint.Portfolio, now)?.Until;
        WatchReply Reply(PortfolioPage page) => new() { Portfolio = page with { RestrictedUntil = pause } };
        if (command.Action == "list")
        {
            var search = command.Search?.Trim() ?? "";
            bool Match(string value) => value.Contains(search, StringComparison.OrdinalIgnoreCase);
            var portfolios = Portfolios(account).ToArray();
            var groups = portfolios.Select(x => x.Header.Group).OfType<string>().Where(x => x.Length > 0)
                .Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var all = portfolios.Where(p => command.Group == null || (p.Header.Group ?? "") == command.Group)
                .Where(p => Match(p.Header.Symbol) || Match(p.Header.Name) || Match(p.Header.Manager)
                    || p.Snapshot?.Holdings.Any(x => Match(x.Code) || Match(x.Name)) == true)
                .Select(p => p.Header).ToArray();
            var visible = all.Where(h => h.State != "已归档").ToArray();
            var filtered = command.Filter switch
            {
                "未读" => visible.Where(h => h.Unread > 0),
                "异常" => visible.Where(h => h.Issue != null),
                "暂停" => visible.Where(h => h.State == "已暂停"),
                "归档" => all.Where(h => h.State == "已归档"),
                _ => visible.AsEnumerable()
            };
            var ordered = filtered.OrderByDescending(h => h.Pinned).ThenByDescending(h => h.Unread > 0)
                .ThenByDescending(h => h.Latest).ThenBy(h => h.Symbol, StringComparer.Ordinal).ToArray();
            return Reply(new(ordered.Skip(command.Offset).Take(30).ToArray(), ordered.Length, All: visible.Length,
                New: visible.Count(h => h.Unread > 0), Errors: visible.Count(h => h.Issue != null),
                Paused: visible.Count(h => h.State == "已暂停"), Groups: groups));
        }
        var symbol = PortfolioCommand.Normalize(command.Symbol);
        var item = GetPortfolio(account, symbol);
        if (command.Action == "preview")
        {
            var created = item == null;
            if (item == null)
            {
                item = new(new(symbol, Guid.NewGuid(), Queued: true, Due: now, Group: PortfolioCommand.NormalizeGroup(command.Group)));
                PutPortfolio(account, item);
            }
            return Reply(new([item.Header], Created: created));
        }
        if (item == null || item.Header.Revision != command.Revision)
            throw new ArgumentException("组合状态已变更，请刷新列表。");
        var h = item.Header;
        if (command.Action == "other-states")
        {
            var rows = new List<PortfolioObservation>();
            using var query = Command("""
                SELECT id,status,stamp FROM portfolio_history WHERE account=$a AND symbol=$s AND status<>'success'
                ORDER BY stamp DESC,id DESC LIMIT 50 OFFSET $o
                """, null, ("$a", account), ("$s", symbol), ("$o", command.Offset));
            using var cursor = query.ExecuteReader();
            while (cursor.Read()) rows.Add(new(cursor.GetString(0), cursor.GetString(1),
                DateTimeOffset.FromUnixTimeMilliseconds(cursor.GetInt64(2)).ToOffset(TimeSpan.FromHours(8))));
            return Reply(new([h], OtherStates: rows.ToArray()));
        }
        if (command.Action == "detail")
        {
            var author = item.Owner != null && Scalar("SELECT body FROM authors WHERE account=$id", null,
                ("$id", item.Owner)) is string content && !WatchProtocol.Decode<Author>(content).Archived ? item.Owner : null;
            var events = new List<PortfolioEvent>();
            var cursor = command.Cursor?.Split(':', 2);
            long stamp = long.MaxValue;
            if (cursor != null && (cursor.Length != 2 || !long.TryParse(cursor[0], out stamp)))
                throw new ArgumentException("时间线游标无效。");
            using var read = Command("""
                SELECT body FROM portfolio_event WHERE account=$a AND symbol=$s
                AND (stamp<$t OR (stamp=$t AND id<$id)) ORDER BY stamp DESC,id DESC LIMIT 5
                """, null, ("$a", account), ("$s", symbol), ("$t", stamp), ("$id", cursor?[1] ?? ""));
            using var reader = read.ExecuteReader();
            while (reader.Read()) events.Add(WatchProtocol.Decode<PortfolioEvent>(reader.GetString(0)));
            var snapshot = command.Cursor == null && item.Snapshot is { } current ? current with { Nav = current.Nav.TakeLast(90).ToArray() } : null;
            bool more = events.Count > 4;
            if (more) events.RemoveAt(4);
            while (true)
            {
                var next = more ? $"{events[^1].Time.ToUnixTimeMilliseconds()}:{events[^1].Id}" : null;
                var reply = Reply(new([h], Snapshot: snapshot, Events: events.ToArray(), Next: next, AuthorAccount: author));
                if (XueqiuBackgroundEntry.FitsPrivateFrame(WatchProtocol.Encode(reply))) return reply;
                if (events.Count <= 1) throw new ArgumentException("单条组合数据超出通信限制。");
                events.RemoveAt(events.Count - 1);
                more = true;
            }
        }
        switch (command.Action)
        {
            case "follow" when h.State is "预览" or "已归档":
            case "resume" when h.State == "已暂停":
                item = item with { Baseline = true, DeferredUnread = 0, PreviousLatest = null };
                h = h with { State = "跟踪中", Queued = true, Due = now, Unread = 0 };
                break;
            case "verify-detail" when h.State == "跟踪中" && !h.Queued && command.Cursor is { Length: > 0 and <= 64 } eventId:
                if (Scalar("SELECT stamp FROM portfolio_event WHERE account=$a AND symbol=$s AND id=$id",
                    null, ("$a", account), ("$s", symbol), ("$id", eventId)) is not long time)
                    throw new ArgumentException("调仓记录不存在。");
                item = item with { RequestedDetail = eventId, DetailTime = DateTimeOffset.FromUnixTimeMilliseconds(time).ToOffset(TimeSpan.FromHours(8)) };
                h = h with { Queued = true, Due = now };
                break;
            case "refresh" when h.State is "跟踪中" or "待预览" or "预览":
                item = item with { ForceForward = true };
                h = h with { Queued = true, Due = now, State = h.State == "预览" ? "待预览" : h.State };
                break;
            case "backfill" when h.State == "跟踪中" && h.History?.Complete != true:
                item = item with { Backfill = true, ForceForward = false };
                h = h with { Queued = true, Due = now };
                break;
            case "pause" when h.State == "跟踪中": h = h with { State = "已暂停", Queued = false, Due = null }; break;
            case "archive": h = h with { State = "已归档", Queued = false, Due = null, Unread = 0 }; break;
            case "group": h = h with { Group = PortfolioCommand.NormalizeGroup(command.Group) }; break;
            case "pin": h = h with { Pinned = !h.Pinned }; break;
            case "read": h = h with { Unread = 0 }; break;
            case "delete" when h.State is "已归档" or "待预览" or "预览":
                Execute("DELETE FROM portfolio WHERE account=$a AND symbol=$s", null, ("$a", account), ("$s", symbol));
                return Reply(new([]));
            default: throw new ArgumentException("当前组合状态不支持该操作。");
        }
        if (h.State is "已暂停" or "已归档")
            item = item with { RequestedDetail = null, DetailTime = null, DeferredUnread = 0 };
        h = h with { Revision = Guid.NewGuid(), Backfilling = item.Backfill && h.State == "跟踪中" };
        PutPortfolio(account, item with { Header = h });
        return Reply(new([h]));
    }

    private PortfolioLocal SaveHistoryBatch(string account, PortfolioLocal original, PortfolioLocal next,
        PortfolioObservation[] observations, SqliteTransaction tx)
    {
        var symbol = original.Header.Symbol;
        var stats = next.Header.History!;
        if (original.ArchiveSize == 0 || original.Header.History == null)
            Execute("DELETE FROM portfolio_history WHERE account=$a AND symbol=$s", tx, ("$a", account), ("$s", symbol));
        foreach (var row in observations)
            Execute("INSERT OR IGNORE INTO portfolio_history VALUES($a,$s,$i,$status,$t)", tx,
                ("$a", account), ("$s", symbol), ("$i", row.Id), ("$status", row.Status), ("$t", row.Time.ToUnixTimeMilliseconds()));
        var actual = Convert.ToInt32(Scalar("SELECT count(*) FROM portfolio_history WHERE account=$a AND symbol=$s",
            tx, ("$a", account), ("$s", symbol)));
        if (actual == stats.Scanned) return next;
        return original with { ArchiveSize = 0, Backfill = true,
            Header = original.Header with { Issue = "跨页编号重复，等待重新核对。", Due = stats.Checked.AddMinutes(5) } };
    }

    internal bool CommitPortfolio(string cookie, PortfolioLocal original, PortfolioLocal next,
        IReadOnlyList<PortfolioEvent> events, bool unread, DateTimeOffset now, PortfolioObservation[]? observations = null)
    {
        var account = PortfolioAccount(cookie);
        var key = original.Header.Symbol;
        // 按会话与版本二次验证，避免换号、暂停或删除时回写迟到结果。
        if (account == null || cookie != ReadLoginCookie() ||
            GetPortfolio(account, key)?.Header.Revision != original.Header.Revision) return false;
        using var tx = db.BeginTransaction();
        if (observations != null)
        {
            tx.Save("archive");
            next = SaveHistoryBatch(account, original, next, observations, tx);
            if (next.ArchiveSize == 0)
            {
                tx.Rollback("archive");
                events = [];
            }
        }
        var added = 0;
        var pending = next.ForwardPage > 1 && !original.Baseline && observations == null;
        var threshold = original.PreviousLatest ?? original.Header.Latest;
        foreach (var row in events)
        {
            var existing = Scalar("SELECT body FROM portfolio_event WHERE account=$a AND symbol=$s AND id=$id", tx,
                ("$a", account), ("$s", key), ("$id", row.Id)) as string;
            if (existing != null)
            {
                var old = WatchProtocol.Decode<PortfolioEvent>(existing);
                // 列表摘要不覆盖详情。补全证据不生成新的未读或提醒，冲突保留原始版本。
                if (!row.HasDetail || old.HasDetail && old.Rows.SequenceEqual(row.Rows)) continue;
                var improved = old.HasDetail || old.Time != row.Time ? old with { Revised = true } : row;
                Execute("UPDATE portfolio_event SET body=$b WHERE account=$a AND symbol=$s AND id=$id", tx,
                    ("$b", WatchProtocol.Encode(improved)), ("$a", account), ("$s", key), ("$id", row.Id));
                continue;
            }
            var fresh = (unread || pending) && threshold is { } last && row.Time >= last;
            if (fresh) added++;
            // 只写入待核对的模拟提醒。必须与同一版本持仓一致，禁止向任何渠道发送。
            var draft = fresh && unread && row.Time > threshold && row.HasDetail && row.Rows.Length > 0 &&
                row.Rows.All(x => x.Before.HasValue && x.Weight.HasValue) && row.Rows.Any(x => x.Before != x.Weight) &&
                next.Snapshot is { } current && current.Source == row.Id && current.Holdings.Length == row.Rows.Length &&
                row.Rows.All(x => current.Holdings.Any(y => y.Code == x.Code && y.Weight == x.Weight));
            var body = WatchProtocol.Encode(row with { Draft = draft });
            Execute("INSERT INTO portfolio_event VALUES($a,$s,$id,$time,$body)", tx,
                ("$a", account), ("$s", key), ("$id", row.Id), ("$time", row.Time.ToUnixTimeMilliseconds()), ("$body", body));
            if (draft)
                Execute("INSERT INTO portfolio_draft VALUES($a,$s,$id,$body)", tx,
                    ("$a", account), ("$s", key), ("$id", row.Id), ("$body", body));
        }
        if (next.Snapshot is { } snapshot && next.Header.Synced == now &&
            (original.Snapshot == null || snapshot.Cash != original.Snapshot.Cash ||
             !snapshot.Holdings.SequenceEqual(original.Snapshot.Holdings)))
            Execute("INSERT OR IGNORE INTO portfolio_snapshot VALUES($a,$s,$t,$body)", tx,
                ("$a", account), ("$s", key), ("$t", now.ToUnixTimeMilliseconds()),
                ("$body", WatchProtocol.Encode(snapshot with { Nav = [] })));
        // 完整日序列单独保存，列表加载和普通增量同步只读取最近 90 个净值点。
        if (next.Snapshot is { Nav.Length: > 0 } updated && next.NavRead != original.NavRead)
        {
            Execute("""
                INSERT INTO portfolio_nav VALUES($a,$s,$series)
                ON CONFLICT(account,symbol) DO UPDATE SET series=excluded.series
                """, tx, ("$a", account), ("$s", key), ("$series", WatchProtocol.Encode(updated.Nav)));
            next = next with { Snapshot = updated with { Nav = updated.Nav.TakeLast(90).ToArray() } };
        }
        var count = Convert.ToInt32(Scalar("SELECT count(*) FROM portfolio_event WHERE account=$a AND symbol=$s",
            tx, ("$a", account), ("$s", key)));
        var latest = Scalar("SELECT max(stamp) FROM portfolio_event WHERE account=$a AND symbol=$s",
            tx, ("$a", account), ("$s", key)) as long?;
        // 跨批补齐近期缺口时，只在上次首页锚点重新出现后释放未读计数。
        if (pending)
        {
            next = next with { DeferredUnread = original.DeferredUnread + added, PreviousLatest = threshold };
            added = 0;
        }
        else if (unread)
        {
            added += original.DeferredUnread;
            next = next with { DeferredUnread = 0, PreviousLatest = null };
        }
        var header = next.Header with
        {
            Revision = Guid.NewGuid(), Events = count, Unread = original.Header.Unread + added,
            Latest = latest.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(latest.Value).ToOffset(TimeSpan.FromHours(8)) : null,
            Attempted = now, Queued = false, Backfilling = next.Backfill
        };
        PutPortfolio(account, next with { Header = header }, tx);
        tx.Commit();
        return true;
    }
}
