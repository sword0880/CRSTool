using System.Security.Cryptography;
using System.Text.Json;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry : IContextualBackgroundPluginEntry
{
    internal const string StockDirectoryJobId = "refresh-stock-directory";
    internal const string AnonymousProbeJobId = "portfolio-anonymous-probe";
    internal const string PortfolioProbeJobId = "portfolio-readonly-probe";

    // Leave room for the Worker RPC envelope around the escaped JSON payload.
    internal static bool FitsPrivateFrame(string payload) =>
        JsonEncodedText.Encode(payload).EncodedUtf8Bytes.Length <= 120 * 1024;

    internal static string EncodeStockPage(WatchReply reply)
    {
        var payload = WatchProtocol.Encode(reply);
        while (!FitsPrivateFrame(payload))
        {
            if (reply.Overview is { Stocks.Length: > 1 } overview)
                reply = reply with { Overview = overview with { Stocks = overview.Stocks[..(overview.Stocks.Length / 2)] } };
            else if (reply.StockVisibility is { Rows.Length: > 1 } visibility)
                reply = reply with { StockVisibility = visibility with { Rows = visibility.Rows[..(visibility.Rows.Length / 2)] } };
            else if (reply.HiddenStocks is { Rows.Length: > 1 } hidden)
                reply = reply with { HiddenStocks = hidden with { Rows = hidden.Rows[..(hidden.Rows.Length / 2)] } };
            else
                break;
            payload = WatchProtocol.Encode(reply);
        }
        return payload;
    }

    public IBackgroundPluginSession CreateSession() => throw new InvalidOperationException("观点追踪需要独立存储上下文。");

    public IBackgroundPluginSession CreateSession(IBackgroundHostContext context) =>
        new Session(context, XueqiuPostApi.Open, StockDirectorySource.ReadAsync);

    internal IBackgroundPluginSession CreateSession(IBackgroundHostContext context,
        Func<System.Net.IWebProxy?, string?, IOriginalPageReader> openOriginalPages) =>
        new Session(context, openOriginalPages, null);

    internal IBackgroundPluginSession CreateSession(IBackgroundHostContext context,
        Func<System.Net.IWebProxy?, IOriginalPageReader>? openOriginalPages,
        Func<CancellationToken, Task<Security[]>>? readStockDirectory = null) =>
        new Session(context, openOriginalPages is null ? null : (route, _) => openOriginalPages(route), readStockDirectory);

    internal IBackgroundPluginSession CreateProbeSession(IBackgroundHostContext context,
        Func<System.Net.IWebProxy?, string?, XueqiuPortfolioApi> openPortfolio) =>
        new Session(context, null, null, openPortfolio);

    private sealed partial class Session(IBackgroundHostContext context,
        Func<System.Net.IWebProxy?, string?, IOriginalPageReader>? openOriginalPages,
        Func<CancellationToken, Task<Security[]>>? readStockDirectory,
        Func<System.Net.IWebProxy?, string?, XueqiuPortfolioApi>? openPortfolio = null)
        : IBackgroundPluginSession, IBackgroundPrivateDataSession, IRoutedPrivateReadSession, IProxyBackgroundSession, IProgressBackgroundSession
    {
        private readonly SemaphoreSlim gate = new(1);
        private WatchStore? store;
        private string? runningTimelineAccount;

        public IReadOnlyList<BackgroundJobDescriptor> DescribeJobs() =>
            [new(WatchProtocol.LeadJobId, "发现雪球发言线索", "0 15 9 * * ?", "China Standard Time", false)
                { RequiresPlanCreation = true, SupportsVpn = true },
             new(StockDirectoryJobId, "更新雪球股票识别目录", "0 15 7 ? * MON-FRI", "China Standard Time", true, RunOnStartup: true),
             new(PortfolioCommand.SyncJob, "同步雪球组合", "0 0/2 * * * ?", "China Standard Time", true)
                { SupportsVpn = true },
             new(AnonymousProbeJobId, "雪球组合匿名只读诊断", "0 0 0 1 1 ? 2099", "China Standard Time", false)
                { Diagnostic = true, SupportsVpn = true },
             new(PortfolioProbeJobId, "雪球组合登录只读诊断", "0 0 0 1 1 ? 2099", "China Standard Time", false)
                { Diagnostic = true, SupportsVpn = true }];

        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = context.OpenDataKey();
            try { store = new WatchStore(context.DataDirectory, key, context as IBackgroundStartupDiagnostics); }
            finally { CryptographicOperations.ZeroMemory(key); }
            return ValueTask.CompletedTask;
        }

        public async Task<string> AccessPrivateDataAsync(string payload, CancellationToken token)
        {
            if (payload.Length > WatchProtocol.MaximumPayload)
                throw new InvalidDataException("观点追踪请求超出大小上限。");
            await gate.WaitAsync(token);
            try
            {
                var request = WatchProtocol.Decode<WatchRequest>(payload);
                var current = store ?? throw new InvalidOperationException("观点追踪尚未启动。");
                var reply = current.Access(request, payload, token, Volatile.Read(ref runningTimelineAccount));
                var encoded = reply.AuthorDirectory is { } directory ? WatchProtocol.EncodeDirectory(directory) :
                    request.Operation is "overview" or "stock-visibility" or "hidden-stocks"
                    ? EncodeStockPage(reply) : WatchProtocol.Encode(reply);
                return FitsPrivateFrame(encoded) ? encoded : WatchProtocol.Encode(new WatchReply(Error: "响应超过通信容量，请升级观点追踪桌面插件以使用分页读取。"));
            }
            catch (ArgumentException error) { return WatchProtocol.Encode(new WatchReply(Error: error.Message)); }
            catch (JsonException) { return WatchProtocol.Encode(new WatchReply(Error: "记录格式无效。")); }
            finally { gate.Release(); }
        }

        public async ValueTask StopAsync(CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try { store?.Dispose(); store = null; }
            finally { gate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync(CancellationToken.None);
            gate.Dispose();
        }
    }
}
