using System.Text.Json;
using CRS.Common.Net;
using CRS.Worker.Abstractions;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Domain;
using CRS.Plugins.NationalTeamWatch.Infrastructure;

namespace CRS.Plugins.NationalTeam.Jobs;

public sealed partial class NationalTeamBackgroundSession
{
    private const string HolderCheckOperation = "hithink-holder-check";
    private sealed record HolderCapture(DateTimeOffset CapturedAt, byte[] Response);

    private string HolderCapturePath(EtfKey key)
    {
        if (key.Market is not ("SSE" or "SZSE") || key.Ticker.Length != 6 || !key.Ticker.All(char.IsAsciiDigit))
            throw new InvalidDataException("Invalid ETF code.");
        return Path.Combine(context.DataDirectory, "hithink-holders", key.Market + "-" + key.Ticker + ".json");
    }

    [NationalTeamJob(HolderCheckOperation, "同花顺ETF前十大持有人采集（手动）", "0 0 0 1 1 ?", "China Standard Time", false, false, true, Group = "collection", MaximumConcurrency = 2, Order = 27)]
    private async Task<BackgroundJobResult> ExecuteHithinkHolderCheck(EtfRequest request, CancellationToken token, Guid? commandId)
    {
        var key = Key(request);
        if (request.Operation != HolderCheckOperation || key.Market is not ("SSE" or "SZSE") || key.Ticker.Length != 6 || !key.Ticker.All(char.IsAsciiDigit))
            return new("Rejected", "InvalidEtf");
        if (!(await workspace!.Etf.ConfigurationAsync(token)).Any(f => f.Market == key.Market && f.Ticker == key.Ticker))
            return new("Rejected", "EtfNotConfigured");
        if (context is not IBackgroundFinancialDataContext gateway) return new("Failed","FinancialDataUnavailable");
        var ticker = key.Ticker + (key.Market == "SSE" ? ".SH" : ".SZ");
        try
        {
            var result = await gateway.FetchFinancialDataAsync(new("holders",ticker),token);
            if (result.Status=="RateLimited") return new("RetryDeferred",result.Status,TimeSpan.FromMinutes(5));
            if (result.Status!="Ok" || result.Response is null) return new("Failed",result.Status);
            var response=result.Response;
            var capture = new HolderCapture(CRS.Timing.BeijingClock.Now, response);
            var check = HithinkEtfHolderSource.Compare(key, capture.CapturedAt, capture.Response, []);
            if (check.Rows.Count == 0)
            {
                return new("NotPublished", "同花顺未返回持有人数据");
            }
            var path = HolderCapturePath(key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(capture), token);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, true);
            }
            finally { File.Delete(temporary); }
            return BackgroundJobResult.Success($"rows={check.Rows.Count};request_id={check.RequestId}");
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or ArgumentException or OverflowException)
        {
            return new("Failed", "同花顺持有人返回格式无效，原采集结果已保留。");
        }
    }

    [NationalTeamQuery(HolderCheckOperation)]
    private async Task<NationalTeamQueryResult> QueryHithinkHolderCheck(EtfRequest request, CancellationToken token)
    {
        var key = Key(request);
        var path = HolderCapturePath(key);
        HithinkHolderCheck check = new(key, null, null, [], []);
        if (File.Exists(path))
        {
            if (new FileInfo(path).Length > 6 * 1024 * 1024) throw new InvalidDataException("Holder capture exceeds limit.");
            var capture = JsonSerializer.Deserialize<HolderCapture>(await File.ReadAllBytesAsync(path, token)) ?? throw new InvalidDataException("Holder capture invalid.");
            var reviewed = await workspace!.Holdings.NamedEtfHoldingsAsync(key, token);
            check = HithinkEtfHolderSource.Compare(key, capture.CapturedAt, capture.Response, reviewed);
        }
        return new(CRS.Serialization.JsonDocumentBlocks.Encode(check,token).Select(row=>JsonSerializer.Serialize(row)).ToArray());
    }

}
