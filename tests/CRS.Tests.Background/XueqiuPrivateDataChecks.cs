using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;

internal static class XueqiuPrivateDataChecks
{
    public static async Task RunAsync(BackgroundPipeClient client, string data, CancellationToken token)
    {
        async Task<WatchReply> Send(WatchRequest request, string? route = null)
        {
            var payload = WatchProtocol.Encode(request);
            BackgroundResponse response;
            while (true)
            {
                response = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                    WorkerProtocol.PrivatePluginData, WatchProtocol.PluginId, JobId:route, Payload: payload), token);
                if (response.Code is not ("RateLimited" or "Busy" or "PluginBusy")) break;
                await Task.Delay(250, token);
            }
            Require(response.Code == "Ok" && response.Payload is not null, $"private endpoint {response.Code}");
            return WatchProtocol.Decode<WatchReply>(response.Payload!);
        }

        var publicReply = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(), "QueryPlugin",
            WatchProtocol.PluginId, Payload: WatchProtocol.Encode(new WatchRequest("authors"))), token);
        Require(publicReply.Code != "Ok" && publicReply.Payload is null, "private records cannot be read through public query");

        await CheckLeadPlanAsync(client, token);
        var nickname = new WatchRequest("author-nickname",new(Account:"9000000998"));
        var denied = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
            WorkerProtocol.PrivatePluginData, WatchProtocol.PluginId, WatchProtocol.LeadJobId,
            Payload:WatchProtocol.Encode(nickname)), token);
        Require(denied.Code=="JobUnavailable" && denied.Payload==null,
            $"未保存路线须拒绝查名，期望 JobUnavailable 且无正文，实际 {denied.Code}，有正文={denied.Payload != null}");
        // 只在隔离的临时服务中创建暂停计划，不排程、不触发采集。
        var added = await client.SendAsync(new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(),
            WorkerProtocol.AddPluginPlan, WatchProtocol.PluginId, WatchProtocol.LeadJobId,
            Cron:"0 15 9 * * ?", Payload:"Paused") { VpnNode="" }, token);
        Require(added.Code is "Ok" or "AcceptedNeedsReconcile", "隔离服务保存暂停线路");
        var lookup = await Send(nickname, WatchProtocol.LeadJobId);
        Require(lookup.Error?.Contains("登录") == true && lookup.Authors == null, "线路私有查询无登录不联网");
        Require((await Send(new("leads"))).Leads is { Total: 0 } initialLeads &&
            initialLeads.Authors.Length == WatchProtocol.InitialAuthors.Count,
            "作者动态线索通过私有管道读取");

        var authors = (await Send(new("authors"))).Authors!;
        Require(authors is [{ Account: "1760673340", Name: "HIS1963", Active: true, Archived: false }] &&
            WatchProtocol.InitialAuthors.Count == 1, "only HIS1963 is seeded by default");
        var first = authors[0];
        var addSecond = new WatchRequest("author-save", Author: new Author("9000000998", "私有测试作者"),
            ChangeId: Guid.NewGuid());
        Require((await Send(addSecond)).Error is null, "add a non-default test author");
        var second = (await Send(new("authors"))).Authors!.Single(x => x.Account == "9000000998");
        Require((await Send(new("alert-subscription", new(Account: first.Account)))).Error == "未知的观点追踪操作。" &&
            (await Send(new("rss-proxy"))).Error == "未知的观点追踪操作。",
            "旧版 Google Alerts 与 RSS 操作入口已关闭");
        var noteUpdate = new WatchRequest("author-save", Author: first with { Note = "本地测试备注" }, ChangeId: Guid.NewGuid());
        Require((await Send(noteUpdate)).Error is null && (await Send(noteUpdate)).Error is null &&
            (await Send(new("authors"))).Authors!.Single(x => x.Account == first.Account).Note == "本地测试备注",
            "作者资料保存、读回与精确重放");
        var stock = new Security("沪市", "600001", "合成样本", "样例行业");
        var candidate = WatchInput.Candidates("$简称(SH600001)$ 以及 HK00700", [stock]);
        Require(candidate.Count == 2 && candidate[0] == stock, "explicit stock candidates");
        var now = WatchProtocol.BeijingNow.AddHours(-1);
        var old = new Opinion(Guid.NewGuid(), first.Account, stock, now.AddDays(-2), Stance.Bullish,
            Attribution.Author, "样本观点：订单增长。", "来源样本", $"https://xueqiu.com/{first.Account}/111", Question: "订单何时兑现？");
        var reversal = old with { Id = Guid.NewGuid(), PublishedAt = now, Stance = Stance.Bearish,
            Url = $"https://xueqiu.com/{first.Account}/112" };
        var positive = old with { Id = Guid.NewGuid(), Account = second.Account, PublishedAt = now,
            Url = $"https://xueqiu.com/{second.Account}/122" };
        var repost = positive with { Id = Guid.NewGuid(), Stance = Stance.Pending, Attribution = Attribution.Repost,
            Url = $"https://xueqiu.com/{second.Account}/123" };
        var unresolved = positive with { Id = Guid.NewGuid(), Security = null, Stance = Stance.Pending, Url = "" };
        foreach (var opinion in new[] { old, reversal, positive, repost, unresolved })
        {
            var request = new WatchRequest("opinion-save", Opinion: opinion, ChangeId: Guid.NewGuid());
            Require((await Send(request)).Error is null, "save opinion");
            Require((await Send(request)).Error is null, "repeat command");
        }

        var duplicate = await Send(new("opinion-save", Opinion: old with { Id = Guid.NewGuid() }, ChangeId: Guid.NewGuid()));
        Require(duplicate.Error is not null, "duplicate source rejected");
        var overview = (await Send(new("overview"))).Overview!;
        Require(overview.Stocks is [{ Bullish: 1, Bearish: 1, Discussions: 3 }] && overview.Unmatched == 1, "matrix counts");
        var detail = (await Send(new("detail", new(Security: stock)))).Detail!;
        Require(detail.Total == 2 && detail.Rows.Any(x => x.Id == reversal.Id), "current detail matches matrix");
        Require((await Send(new("detail", new(Security: stock, Mode: "timeline")))).Detail!.Total == 4, "timeline includes history");
        Require((await Send(new("detail", new(Mode: "pending")))).Detail!.Total == 1, "unresolved record stays reviewable");
        Require((await Send(new("detail", new(Mode: "questions")))).Detail!.Total >= 1, "research questions use saved opinions");

        var changed = detail.Rows.Single(x => x.Id == reversal.Id) with { Stance = Stance.Bullish };
        Require((await Send(new("opinion-save", Opinion: changed, ChangeId: Guid.NewGuid()))).Error is null, "correct saved opinion");
        Require((await Send(new("opinion-save", Opinion: changed, ChangeId: Guid.NewGuid()))).Error is not null, "reject stale revision");
        Require((await Send(new("overview"))).Overview!.Stocks is [{ Bullish: 2, Bearish: 0 }], "corrected matrix");
        await XueqiuPostBodyChecks.RunAsync(request => Send(request), first.Account, $"https://xueqiu.com/{first.Account}/181");

        var archive = new WatchRequest("author-save", Author: second with { Active = false, Archived = true }, ChangeId: Guid.NewGuid());
        Require((await Send(archive)).Error is null && (await Send(archive)).Error is null, "author removal and exact replay");
        var archivedSecond = (await Send(new("authors"))).Authors!.Single(x => x.Account == second.Account);
        Require(archivedSecond is { Active: false, Archived: true }, "removed author state is persisted without physical deletion");

        var database = Path.Combine(data, "plugins", WatchProtocol.PluginId, "opinions.db");
        using var stream = new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var header = new byte[16];
        stream.ReadExactly(header);
        Require(!header.AsSpan().SequenceEqual("SQLite format 3\0"u8), "private database uses encrypted pages");
        Console.WriteLine("PASS 雪球观点追踪：私有管道、独立加密库、作者配置、API 动态、识别、幂等、统计、历史、待确认及纠正。");
    }

    private static async Task CheckLeadPlanAsync(BackgroundPipeClient client, CancellationToken token)
    {
        // 计划按插件和任务编号分页。新增插件后，雪球任务可能落在下一页。
        string? cursor = null;
        for (var page = 1; ; page++)
        {
            var options = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                WorkerProtocol.GetPluginPlanOptions, Cursor: cursor), token);
            Require(options.Code == "Ok" && options.Jobs is not null, $"查询计划第 {page} 页失败，返回 {options.Code}");
            var plan = options.Jobs!.SingleOrDefault(job => job.PluginId == WatchProtocol.PluginId &&
                job.JobId == WatchProtocol.LeadJobId);
            if (plan is not null)
            {
                Require(plan.Revision == 0 && !plan.Enabled,
                    $"雪球 API 采集计划应默认未排程，实际 Revision={plan.Revision}，Enabled={plan.Enabled}");
                Console.WriteLine($"PASS 雪球 API 采集计划位于第 {page} 页，默认未排程。");
                return;
            }
            Require(options.NextCursor is not null, $"已查完 {page} 页，未找到雪球 API 采集计划");
            Require(string.CompareOrdinal(options.NextCursor, cursor) > 0, $"计划第 {page} 页游标未前进");
            cursor = options.NextCursor;
        }
    }

    private static void Require(bool success, string check)
    {
        if (!success) throw new InvalidOperationException($"雪球观点追踪验证失败：{check}");
    }
}
