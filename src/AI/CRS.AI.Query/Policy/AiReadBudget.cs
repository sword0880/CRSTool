namespace CRS.AI.Query;

/// <summary>所有主体共享同一滑动窗口。每次准入只入队、过期各一次，无需扫描全部主体。</summary>
internal sealed class AiReadBudget(AiReadPolicyLimits limits, TimeProvider clock)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly object gate = new();
    private readonly Queue<(long Timestamp, string Subject)> calls = new();
    private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);

    internal bool TryReserve(string subjectHash)
    {
        lock (gate)
        {
            // 锁内取单调时间，保证并发请求按入队时间依次过期。
            var now = clock.GetTimestamp();
            while (calls.TryPeek(out var oldest) && clock.GetElapsedTime(oldest.Timestamp, now) >= Window)
            {
                calls.Dequeue();
                if (--counts[oldest.Subject] == 0) counts.Remove(oldest.Subject);
            }

            if (calls.Count >= limits.MaxTotalCallsPerMinute) return false;
            if (!counts.TryGetValue(subjectHash, out var count) && counts.Count >= limits.MaxSubjects)
                return false;
            if (count >= limits.MaxCallsPerMinute) return false;

            counts[subjectHash] = count + 1;
            calls.Enqueue((now, subjectHash));
            return true;
        }
    }
}
