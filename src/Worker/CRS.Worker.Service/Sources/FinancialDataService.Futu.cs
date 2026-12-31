using CRS.Worker.Ipc;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CRS.Common.Net;
using CRS.Worker.Abstractions;

namespace CRS.Worker.Service;

public sealed partial class FinancialDataService
{
    public FutuSettings ReadFutu()
    {
        using var credential = store.ReadFutu();
        return credential.Settings;
    }

    public FutuSettings SaveFutu(FutuEdit edit) => store.SaveFutu(edit);

    public Task<FutuResult> QueryFutuAsync(string? code, CancellationToken token) => QueryQuotesAsync(code, token);

    // 港股研究使用相同的密钥、签名、版本保护和来源预算，不能传入自定义路径或其他市场代码。
    private async Task<FinancialDataReply> HongKongSnapshotsAsync(FinancialDatasetRequest request, CancellationToken token)
    {
        var codes = request.Codes;
        if (codes is not { Count: >= 1 and <= 80 } || codes.Any(c => c is null || !Regex.IsMatch(c, @"\AHK\.[0-9]{5}\z")) ||
            codes.Distinct(StringComparer.Ordinal).Count() != codes.Count || request.Report is not null || request.Period is not null ||
            request.Limit is not null || request.Offset is not null || request.Tag is not null) return new("InvalidRequest");
        byte[]? body = null;
        var result = await QueryQuotesAsync(codes[0], token, codes, data => body = data);
        return result.Status == "Connected" && body is not null ? new("Ok", body) : new(result.Status);
    }

    /// <summary>
    /// 单只港股的年报与分红：Tag 为 income、balance、cashflow、indicators 或 dividends，每次一个富途请求。
    /// 与快照共用凭据版本保护和 FUTU 来源预算。
    /// </summary>
    private async Task<FinancialDataReply> HongKongFundamentalsAsync(FinancialDatasetRequest request, CancellationToken token)
    {
        if (request.Codes is not { Count: 1 } || !Regex.IsMatch(request.Codes[0] ?? "", @"\AHK\.[0-9]{5}\z") ||
            request.Tag is not ("income" or "balance" or "cashflow" or "indicators" or "dividends") ||
            request.Report is not null || request.Period is not null || request.Limit is not null || request.Offset is not null)
            return new("InvalidRequest");
        var initial = ReadFutu().Configuration;
        if (!initial.Enabled || !initial.HasKey) return new("NotConfigured");
        string status;
        byte[]? body = null;
        try
        {
            using var lease = await sources.AcquireAsync(ResearchPluginId, FutuQuoteClient.Host,
                new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0), token);
            using var current = store.ReadFutu();
            if (current.Settings.Configuration.Revision != initial.Revision) return new("ConfigurationChanged");
            DateTimeOffset? retry = null;
            try { (status, body, retry) = await (futu ?? new FutuQuoteClient()).FundamentalsAsync(current, request.Codes[0], request.Tag, token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { status = "Unavailable"; }
            catch (HttpRequestException) { status = "Unavailable"; }
            catch (CryptographicException) { status = "AuthorizationFailed"; }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentOutOfRangeException)
            { status = "InvalidResponse"; }
            lease.Complete(status switch
            {
                "RateLimited" => 429, "Unavailable" or "InvalidResponse" or "QuotaUnavailable" => 503,
                "AuthorizationFailed" or "PermissionDenied" => 401, _ => 200
            }, retry);
        }
        catch (SourceBudgetUnavailableException) { status = "RateLimited"; }
        if (ReadFutu().Configuration.Revision != initial.Revision) return new("ConfigurationChanged");
        if (status == "Connected" && body is { Length: > 80000 }) return new("PayloadTooLarge");
        return status == "Connected" && body is not null ? new("Ok", body) : new(status);
    }

    private async Task<FutuResult> QueryQuotesAsync(string? code, CancellationToken token,
        IReadOnlyList<string>? batch = null, Action<byte[]>? receive = null)
    {
        if (code != null && !Regex.IsMatch(code, @"\A(HK\.[0-9]{5}|US\.[A-Z][A-Z0-9-]{0,14})\z"))
            return new("InvalidSymbol");
        var initial = ReadFutu().Configuration;
        if (!initial.Enabled || !initial.HasKey) return new("NotConfigured");
        FutuResult result;
        try
        {
            using var lease = await sources.AcquireAsync("settings", FutuQuoteClient.Host,
                new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0), token);
            using var current = store.ReadFutu();
            // 等待期间换密钥或禁用时，原查询不得继续。
            if (current.Settings.Configuration.Revision != initial.Revision) return new("ConfigurationChanged");
            DateTimeOffset? retry = null;
            try { (result, retry) = await (futu ?? new FutuQuoteClient()).QueryAsync(current, code, token, batch, receive); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { result = new("Unavailable"); }
            catch (HttpRequestException) { result = new("Unavailable"); }
            catch (CryptographicException) { result = new("AuthorizationFailed"); }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentOutOfRangeException)
            { result = new("InvalidResponse"); }
            lease.Complete(result.Status switch
            {
                "RateLimited" => 429, "Unavailable" or "InvalidResponse" or "QuotaUnavailable" => 503,
                "AuthorizationFailed" or "PermissionDenied" => 401, _ => 200
            }, retry);
        }
        catch (SourceBudgetUnavailableException) { result = new("RateLimited"); }
        if (ReadFutu().Configuration.Revision != initial.Revision) return new("ConfigurationChanged");
        store.RecordFutu(initial.Revision, result.Status, result.Status == "Connected" ? CRS.Timing.BeijingClock.Now : null);
        return result;
    }
}
