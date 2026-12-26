using CRS.Worker.Ipc;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CRS.Common.Net;
using CRS.Worker.Abstractions;

namespace CRS.Worker.Service;

public sealed record FutuCredential(FutuSettings Settings, string AppKey, byte[] PrivateKey) : IDisposable
{
    public override string ToString() => Settings.Configuration.ToString();
    public void Dispose() => CryptographicOperations.ZeroMemory(PrivateKey);
}

public sealed partial class FinancialDataService
{
    public FutuSettings ReadFutu()
    {
        using var credential = store.ReadFutu();
        return credential.Settings;
    }

    public FutuSettings SaveFutu(FutuEdit edit) => store.SaveFutu(edit);

    public async Task<FutuResult> QueryFutuAsync(string? code, CancellationToken token)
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
            try { (result, retry) = await (futu ?? new FutuQuoteClient()).QueryAsync(current, code, token); }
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
