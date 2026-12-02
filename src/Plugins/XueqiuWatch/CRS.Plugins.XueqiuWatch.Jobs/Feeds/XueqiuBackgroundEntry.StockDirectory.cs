using System.Text.Json;
using System.Xml;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry
{
    private sealed partial class Session
    {
        private async Task<BackgroundJobResult> RefreshStockDirectoryAsync(CancellationToken token)
        {
            if (readStockDirectory is null) return new("Rejected");
            var today = WatchProtocol.BeijingNow;
            await gate.WaitAsync(token);
            try
            {
                var current = store ?? throw new InvalidOperationException("观点追踪尚未启动。");
                if (current.HasStockDirectory(today)) return BackgroundJobResult.Success("证券目录已在今天更新。");
            }
            finally { gate.Release(); }

            Security[] stocks;
            try { stocks = await readStockDirectory(token); }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or XmlException or
                ArgumentException or KeyNotFoundException or InvalidOperationException ||
                error is OperationCanceledException && !token.IsCancellationRequested)
            {
                var status = error is HttpRequestException { StatusCode: { } code } ? $"（HTTP {(int)code}）" : "";
                return new("RetryDeferred", $"证券目录暂未更新{status}，继续使用上次成功的目录。", TimeSpan.FromHours(2));
            }

            await gate.WaitAsync(token);
            try
            {
                var current = store ?? throw new InvalidOperationException("观点追踪尚未启动。");
                if (current.HasStockDirectory(today)) return BackgroundJobResult.Success("证券目录已在今天更新。");
                var count = current.SaveStockDirectory(stocks, WatchProtocol.BeijingNow, token);
                return BackgroundJobResult.Success($"证券目录已更新，共 {stocks.Length} 条目录记录，重新识别 {count} 篇历史原帖。");
            }
            finally { gate.Release(); }
        }
    }
}
