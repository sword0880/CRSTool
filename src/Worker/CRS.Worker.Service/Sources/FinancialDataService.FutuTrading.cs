using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

/// <summary>
/// 富途交易只读诊断。每次只做一步，并且只在 Worker 内部解析响应，用来确认接口实际能返回哪些数据。
/// 诊断不写入账本，也不改动行情配置的状态。
/// </summary>
public sealed partial class FinancialDataService
{
    // IPC 服务端在 20 秒时取消请求；预留余量后返回已完成部分，不让整份报告丢失。
    private static readonly TimeSpan TradeProbeBudget = TimeSpan.FromSeconds(16);
    private static readonly TimeSpan TradeRequestReserve = TimeSpan.FromSeconds(4);

    public async Task<FutuTradeProbeReport> ProbeFutuTradingAsync(string sid,FutuTradeProbeRequest request, CancellationToken token)
    {
        if (request.Step is not ("accounts" or "trades" or "cash") || request.Account is < 0 or > 19 ||
            request.Days is < 1 or > 3650 || request.Market is { } m && !FutuTradeQuery.Markets.Contains(m))
            return new("InvalidRequest", [], []);
        using var credential=store.ReadPersonalFutu(sid);
        var initial = credential.Settings.Configuration;
        if (!initial.Enabled || !initial.HasKey) return new("NotConfigured", [], []);
        var run = new TradeProbeRun(this,sid, initial.Revision, token);
        var accounts = await run.AccountsAsync();
        if (request.Step == "accounts" || accounts is null) return run.Report(accounts, null, 0);
        if (request.Account >= accounts.Count) return run.Report(accounts, null, 0, "AccountNotFound");
        var account = accounts[request.Account];
        var end = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
        var start = end - request.Days * 86_400_000_000L;
        if (request.Step == "cash")
        {
            await run.CashLogsAsync(account.Id, start, end);
            return run.Report(accounts, null, request.Days);
        }
        await run.PositionsAsync(account.Id);
        var market = request.Market ?? account.DefaultMarket;
        if (market is null) { run.Skip("fills", "NoSupportedMarket"); run.Skip("fees", "NoOrder"); }
        else if (await run.FillsAsync(account.Id, market, start, end) is { } order) await run.FeesAsync(account.Id, order);
        else run.Skip("fees", "NoOrder");
        return run.Report(accounts, market, request.Days);
    }

    private sealed record TradeAccount(string Id, FutuTradeAccountInfo Info)
    {
        public string? DefaultMarket => Info.Markets.Contains(1) ? "HK" : Info.Markets.Contains(2) ? "US" : Info.Markets.Contains(4) ? "HKCC" : null;
    }

    private sealed class TradeProbeRun(FinancialDataService owner,string sid, long revision, CancellationToken outer)
    {
        private readonly List<FutuTradeEndpoint> endpoints = [];
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private string? stopped;

        public FutuTradeProbeReport Report(IReadOnlyList<TradeAccount>? accounts, string? market, int days, string? status = null) =>
            new(status ?? stopped ?? "Completed", accounts?.Select(x => x.Info).ToArray() ?? [], endpoints.ToArray(), market, days);

        public void Skip(string name, string status) => endpoints.Add(new(name, stopped is null ? status : "NotRun", 0, null, 0));

        public async Task<IReadOnlyList<TradeAccount>?> AccountsAsync()
        {
            var accounts = new List<TradeAccount>();
            await SendAsync(FutuTradeQuery.Accounts(), data =>
            {
                var rows = Array(data, "accounts");
                foreach (var row in rows.Take(20))
                {
                    var id = Text(row, "account_id_str");
                    if (id is not { Length: > 0 and <= 32 } || !id.All(char.IsAsciiDigit)) throw new FormatException();
                    var markets = row.TryGetProperty("enable_market", out var list) && list.ValueKind == JsonValueKind.Array
                        ? list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out _))
                            .Select(x => x.GetInt32()).Distinct().Order().ToArray()
                        : [];
                    accounts.Add(new(id, new(accounts.Count, Label(Text(row, "acc_type")) ?? "", Label(Text(row, "security_firm")) ?? "", markets)));
                }
                return Summary(rows, labels: rows.SelectMany(x => new[] { Text(x, "acc_type"), Text(x, "security_firm") }));
            });
            return stopped is null || accounts.Count > 0 ? accounts : null;
        }

        public Task PositionsAsync(string account) => SendAsync(FutuTradeQuery.Positions(account), data =>
        {
            var rows = data is { ValueKind: JsonValueKind.Array } d ? d.EnumerateArray().ToArray() : [];
            return Summary(rows, labels: rows.SelectMany(x => new[] { Text(x, "currency"), Text(x, "security_type"), Text(x, "position_side") }));
        });

        public async Task<string?> FillsAsync(string account, string market, long start, long end)
        {
            string? order = null;
            await SendAsync(FutuTradeQuery.Fills(account, market, start, end), data =>
            {
                var rows = Array(data, "order_fills");
                order = rows.Select(x => Text(x, "order_id")).FirstOrDefault(x => x is { Length: > 0 and <= 32 } && x.All(char.IsAsciiLetterOrDigit));
                var times = rows.Select(x => Long(x, "create_time")).OfType<long>().Where(x => x > 0).ToArray();
                return Summary(rows, data, labels: rows.SelectMany(x => new[] { Text(x, "trd_side"), Text(x, "status") }),
                    earliest: times.Length == 0 ? null : Micro(times.Min()), latest: times.Length == 0 ? null : Micro(times.Max()));
            });
            return order;
        }

        public Task FeesAsync(string account, string order) => SendAsync(FutuTradeQuery.Fees(account, order), data =>
        {
            var rows = Array(data, "fees");
            return Summary(rows, labels: rows.Select(x => Text(x, "type")).Append(data is { } d ? Text(d, "currency") : null),
                extraFields: data is { ValueKind: JsonValueKind.Object } top ? top.EnumerateObject().Select(x => x.Name) : null);
        });

        public Task CashLogsAsync(string account, long start, long end) => SendAsync(FutuTradeQuery.CashLogs(account, start, end), data =>
        {
            var rows = Array(data, "cash_logs");
            var times = rows.Select(x => Text(x, "created_time"))
                .Select(x => DateTime.TryParseExact(x, "MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : (DateTime?)null)
                .OfType<DateTime>().ToArray();
            // 上游未声明流水时间的时区，报告保留原始钟面时间并注明。
            string? Show(DateTime? t) => t?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "（时区未声明）";
            return Summary(rows, data, labels: rows.Select(x => Text(x, "transaction_name")),
                earliest: times.Length == 0 ? null : Show(times.Min()), latest: times.Length == 0 ? null : Show(times.Max()));
        });

        private async Task SendAsync(FutuTradeQuery query, Func<JsonElement?, Parsed> parse)
        {
            if (stopped is not null) { endpoints.Add(new(query.Endpoint, "NotRun", 0, null, 0)); return; }
            if (clock.Elapsed > TradeProbeBudget - TradeRequestReserve) { stopped = "Truncated"; endpoints.Add(new(query.Endpoint, "NotRun", 0, null, 0)); return; }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(outer);
            deadline.CancelAfter(TradeProbeBudget - clock.Elapsed);
            var watch = Stopwatch.StartNew();
            FutuTradeResponse response;
            try
            {
                using var lease = await owner.sources.AcquireAsync("futu-trade", FutuQuoteClient.Host,
                    new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0), deadline.Token);
                using (var credential = owner.store.ReadPersonalFutu(sid))
                {
                    // 排队期间更换或停用密钥时，不用旧配置继续请求。
                    if (credential.Settings.Configuration.Revision != revision || !credential.Settings.Configuration.Enabled)
                    {
                        stopped = "ConfigurationChanged";
                        endpoints.Add(new(query.Endpoint, "NotRun", 0, null, 0));
                        return;
                    }
                    try { response = await (owner.futuTrade ?? new FutuTradeClient()).GetAsync(credential, query, deadline.Token); }
                    // 本次诊断自己的时限到期不算上游故障，不计入来源冷却；HttpClient 超时才算不可用。
                    catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { response = new(0, "Unavailable", null, null, null); }
                    catch (HttpRequestException) { response = new(0, "Unavailable", null, null, null); }
                    catch (CryptographicException) { response = new(0, "AuthorizationFailed", null, null, null); }
                    catch (JsonException) { response = new(0, "InvalidResponse", null, null, null); }
                }
                lease.Complete(response.Status switch
                {
                    "RateLimited" => 429, "Unavailable" or "InvalidResponse" => 503,
                    "AuthorizationFailed" or "PermissionDenied" => 401, _ => 200
                }, response.Retry);
            }
            catch (SourceBudgetUnavailableException) { response = new(0, "RateLimited", null, null, null); }
            catch (OperationCanceledException) when (!outer.IsCancellationRequested)
            {
                stopped = "Truncated";
                endpoints.Add(new(query.Endpoint, "NotRun", 0, null, watch.ElapsedMilliseconds));
                return;
            }
            if (response.Status != "Ok")
            {
                endpoints.Add(new(query.Endpoint, response.Status, response.Http, response.ErrorCode, watch.ElapsedMilliseconds));
                // 业务错误可能只影响该市场或接口；认证、限流和网络故障则停止后续请求。
                if (response.Status != "BusinessError") stopped = response.Status;
                return;
            }
            try
            {
                var p = parse(response.Data);
                endpoints.Add(new(query.Endpoint, "Ok", response.Http, response.ErrorCode, watch.ElapsedMilliseconds,
                    p.Records, p.Completed, p.Earliest, p.Latest, p.Fields, p.Labels));
            }
            catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or FormatException)
            {
                endpoints.Add(new(query.Endpoint, "InvalidResponse", response.Http, response.ErrorCode, watch.ElapsedMilliseconds));
            }
        }
    }

    private sealed record Parsed(int Records, bool? Completed, string? Earliest, string? Latest, string[] Fields, string[] Labels);

    private static Parsed Summary(JsonElement[] rows, JsonElement? page = null, IEnumerable<string?>? labels = null,
        string? earliest = null, string? latest = null, IEnumerable<string>? extraFields = null)
    {
        bool? completed = page is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("completed", out var c) &&
            c.ValueKind is JsonValueKind.True or JsonValueKind.False ? c.GetBoolean() : null;
        var fields = rows.Where(x => x.ValueKind == JsonValueKind.Object).SelectMany(x => x.EnumerateObject().Select(y => y.Name))
            .Concat(extraFields ?? []).Where(x => x.Length is > 0 and <= 40 && x.All(y => char.IsAsciiLetterOrDigit(y) || y == '_'))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(60).ToArray();
        var named = (labels ?? []).Select(Label).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(20).ToArray();
        return new(rows.Length, completed, earliest, latest, fields, named);
    }

    private static JsonElement[] Array(JsonElement? data, string name) =>
        data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().ToArray() : [];

    private static string? Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement row, string name)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : null;
    }

    private static string Micro(long value) =>
        CRS.Timing.BeijingClock.Normalize(DateTimeOffset.FromUnixTimeMilliseconds(value / 1000)).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    /// <summary>分类标签只保留短文本，去掉控制字符和数字串，避免带出账号、金额或订单号。</summary>
    private static string? Label(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = new string(value.Where(x => !char.IsControl(x)).ToArray()).Trim();
        if (text.Length > 40) text = text[..40];
        return text.Length == 0 || text.Count(char.IsAsciiDigit) >= 4 ? null : text;
    }
}
