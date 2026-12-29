using System.Diagnostics;

namespace CRS.Plugins.XueqiuWatch.Wpf;

/// <summary>
/// 调度可见行正文预读等后台请求，让用户操作的前台请求先进入 Worker。
/// Worker 对私有资料只允许一个在途请求、不排队，并对同一身份限制每 10 秒 64 次。
/// 预读不让路时，前台查询会反复收到繁忙并每 250 毫秒重试。
/// </summary>
internal sealed class BackgroundReadPacer
{
    /// <summary>后台请求每 10 秒最多 40 次，给前台请求留出余量。</summary>
    internal const int DefaultBudget = 40;
    internal static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan ForegroundPoll = TimeSpan.FromMilliseconds(50);
    /// <summary>前台请求最多等这么久让在途后台请求结束，之后照常发送并沿用原有繁忙重试。</summary>
    internal static readonly TimeSpan ForegroundWaitLimit = TimeSpan.FromSeconds(1);

    private readonly object sync = new();
    private readonly Queue<long> sent = new();
    private readonly int budget;
    private readonly TimeSpan window;
    private readonly Func<long> clock;
    private int foreground;
    private int backgroundActive;

    internal BackgroundReadPacer(int budget = DefaultBudget, TimeSpan? window = null, Func<long>? clock = null)
    {
        this.budget = budget >= 1 ? budget : throw new ArgumentOutOfRangeException(nameof(budget));
        this.window = window ?? DefaultWindow;
        this.clock = clock ?? Stopwatch.GetTimestamp;
    }

    /// <summary>登记一个前台请求，并在发送前短暂等待在途后台请求结束。</summary>
    internal async Task<IDisposable> EnterForegroundAsync(CancellationToken token)
    {
        lock (sync) foreground++;
        var lease = new Lease(this, background: false);
        try
        {
            // 等待上限按真实时间计算。注入的时钟只用于后台额度窗口，不能让前台无限等待。
            var started = Stopwatch.GetTimestamp();
            while (BackgroundActive && Stopwatch.GetElapsedTime(started) < ForegroundWaitLimit)
                await Task.Delay(TimeSpan.FromMilliseconds(10), token);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>等到没有前台请求且未超出后台额度时，登记一个后台请求。</summary>
    internal async Task<IDisposable> EnterBackgroundAsync(CancellationToken token)
    {
        while (true)
        {
            if (TryStartBackground() is not { } wait) return new Lease(this, background: true);
            // 额度窗口可能长达数秒，期间仍按前台轮询间隔复查，前台请求结束后不必等完整窗口。
            await Task.Delay(wait < ForegroundPoll ? wait : ForegroundPoll, token);
        }
    }

    /// <summary>可以发送时返回 null 并登记；否则返回建议的等待时间。</summary>
    internal TimeSpan? TryStartBackground()
    {
        lock (sync)
        {
            if (foreground > 0) return ForegroundPoll;
            var now = clock();
            var windowTicks = (long)(window.TotalSeconds * Stopwatch.Frequency);
            while (sent.TryPeek(out var oldest) && now - oldest >= windowTicks) sent.Dequeue();
            if (sent.Count >= budget)
            {
                var remaining = TimeSpan.FromSeconds((double)(sent.Peek() + windowTicks - now) / Stopwatch.Frequency);
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);
            }
            sent.Enqueue(now);
            backgroundActive++;
            return null;
        }
    }

    internal bool BackgroundActive { get { lock (sync) return backgroundActive > 0; } }
    internal bool ForegroundActive { get { lock (sync) return foreground > 0; } }

    /// <summary>归还 <see cref="TryStartBackground"/> 登记的在途名额。</summary>
    internal void EndBackground() => Release(background: true);

    private void Release(bool background)
    {
        lock (sync)
        {
            if (background) backgroundActive--;
            else foreground--;
        }
    }

    private sealed class Lease(BackgroundReadPacer owner, bool background) : IDisposable
    {
        private BackgroundReadPacer? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.Release(background);
    }
}
