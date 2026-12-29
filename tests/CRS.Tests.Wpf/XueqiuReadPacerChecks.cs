using System.Diagnostics;
using CRS.Plugins.XueqiuWatch.Wpf;

/// <summary>正文预读让路给用户操作，并受每 10 秒额度限制。使用可控时钟，不依赖真实等待。</summary>
internal static class XueqiuReadPacerChecks
{
    internal static async Task RunAsync()
    {
        var passed = 0;
        void Check(bool ok, string text) { if (!ok) throw new Exception("预读调度：" + text); passed++; Console.WriteLine("PASS 预读调度：" + text); }

        var now = 0L;
        var pacer = new BackgroundReadPacer(budget: 3, window: TimeSpan.FromSeconds(10), clock: () => now);
        long Seconds(double value) => (long)(value * Stopwatch.Frequency);

        for (var i = 0; i < 3; i++)
        {
            Check(pacer.TryStartBackground() is null, $"额度内第 {i + 1} 次预读立即发送");
            pacer.EndBackground();
        }
        var wait = pacer.TryStartBackground();
        Check(wait is { } w && w > TimeSpan.FromSeconds(9.9) && w <= TimeSpan.FromSeconds(10), "额度按发送次数计算，请求完成后仍占用窗口");
        now += Seconds(10);
        Check(pacer.TryStartBackground() is null, "窗口过去后恢复额度");
        pacer.EndBackground();
        Check(!pacer.BackgroundActive, "归还后没有在途预读");

        using (await pacer.EnterForegroundAsync(default).WaitAsync(TimeSpan.FromSeconds(3)))
        {
            Check(pacer.ForegroundActive, "前台请求已登记");
            Check(pacer.TryStartBackground() == BackgroundReadPacer.ForegroundPoll, "前台请求在途时预读等待");
        }
        Check(!pacer.ForegroundActive, "前台请求结束后释放");

        // 在途预读期间进入的前台请求最多等一秒，然后照常发送，避免预读卡住用户操作。
        var real = new BackgroundReadPacer(budget: 10);
        using (var background = await real.EnterBackgroundAsync(default))
        {
            var watch = Stopwatch.StartNew();
            using (await real.EnterForegroundAsync(default).WaitAsync(TimeSpan.FromSeconds(3)))
                Check(watch.Elapsed >= TimeSpan.FromMilliseconds(900) && watch.Elapsed < TimeSpan.FromSeconds(2.5),
                    "预读未结束时前台请求等待约一秒后照常发送");
        }
        var released = new BackgroundReadPacer(budget: 10);
        var prefetch = await released.EnterBackgroundAsync(default);
        var foregroundTask = released.EnterForegroundAsync(default);
        await Task.Delay(50);
        prefetch.Dispose();
        var timer = Stopwatch.StartNew();
        using (await foregroundTask.WaitAsync(TimeSpan.FromSeconds(3)))
            Check(timer.Elapsed < TimeSpan.FromMilliseconds(500), "预读结束后前台请求立即发送");

        using var cancel = new CancellationTokenSource();
        var blocked = new BackgroundReadPacer(budget: 10);
        var holder = await blocked.EnterForegroundAsync(default);
        var waiting = blocked.EnterBackgroundAsync(cancel.Token);
        await Task.Delay(100);
        Check(!waiting.IsCompleted, "前台持续占用时预读保持等待");
        cancel.Cancel();
        try { await waiting; throw new Exception("预读等待未响应取消。"); }
        catch (OperationCanceledException) { }
        holder.Dispose();
        Check(!blocked.BackgroundActive && !blocked.ForegroundActive, "取消的预读不占用名额");
        Console.WriteLine($"PASS 预读调度 {passed} 项。");
    }
}
