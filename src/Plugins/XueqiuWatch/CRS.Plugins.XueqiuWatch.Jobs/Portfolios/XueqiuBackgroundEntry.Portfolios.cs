using System.Net;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry
{
    private sealed partial class Session
    {
        private async Task<BackgroundJobResult> SyncPortfolioAsync(IWebProxy? proxy, CancellationToken token)
        {
            if (Interlocked.Exchange(ref probingPortfolio, 1) != 0) return new("Rejected", "组合诊断正在执行。");
            try
            {
                PortfolioLocal original;
                string cookie;
                await gate.WaitAsync(token);
                try
                {
                    var db = store ?? throw new InvalidOperationException("观点追踪尚未启动。");
                    var now = WatchProtocol.BeijingNow;
                    var session = db.ReadLoginCookie();
                    var account = WatchStore.PortfolioAccount(session);
                    if (session == null || account == null || db.NextPortfolio(account, now) is not { } task)
                        return BackgroundJobResult.Success("没有待同步组合。");
                    if (db.ReadEndpointPause(XueqiuEndpoint.Portfolio, now) is { } pause)
                        return new("Rejected", $"组合冷却至 {pause.Until:yyyy-MM-dd HH:mm:ss zzz}。");
                    original = task;
                    cookie = session;
                }
                finally { gate.Release(); }

                await using var api = (openPortfolio ?? XueqiuPortfolioApi.Open)(proxy, cookie);
                var result = await api.SyncAsync(original, token);
                await gate.WaitAsync(CancellationToken.None);
                try
                {
                    var db = store ?? throw new InvalidOperationException("观点追踪已停止。");
                    if (result.Blocked != null)
                        new PortfolioProbeResult(original.Header.Symbol, result.Time, [result.Blocked]).SavePause(db);
                    token.ThrowIfCancellationRequested();
                    if (!db.CommitPortfolio(cookie, original, result.Item, result.Events, result.Unread, result.Time, result.Observations))
                        return new("Rejected", "会话或跟踪状态已变化，本轮结果已丢弃。");
                    return result.Item.Header.Issue is { } error ? new("Rejected", error) :
                        BackgroundJobResult.Success($"组合已同步，本次核对 {result.Events.Length} 条调仓记录。");
                }
                finally { gate.Release(); }
            }
            finally { Volatile.Write(ref probingPortfolio, 0); }
        }
    }
}
