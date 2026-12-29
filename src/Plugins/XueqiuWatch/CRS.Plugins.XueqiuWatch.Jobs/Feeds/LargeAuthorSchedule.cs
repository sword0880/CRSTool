using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

// Targets are eligibility intervals, not promises: the upstream request budget is never increased.
internal static class LargeAuthorSchedule
{
    internal const int Threshold = 54;
    internal static bool Applies(int authorCount, CollectionFrequency frequency) =>
        authorCount > Threshold || frequency.Revision > 0;

    // 人工档位不可被活跃度覆盖。自动提频的普通作者也不能插到手动重点前面。
    internal static int Rank(AuthorPriority? priority) => priority switch
    {
        AuthorPriority.High => 0,
        AuthorPriority.Normal => 1,
        null => 2,
        _ => 3
    };

    internal static int AutomaticMinutes(int minutes, DateTimeOffset now, CollectionFrequency frequency)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        if (local.Hour < 6) return Math.Min(1440, minutes * 2);
        var minute = local.Hour * 60 + local.Minute;
        var trading = local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            && minute is (>= 570 and < 690) or (>= 780 and < 900);
        return Math.Min(1440, trading ? Math.Max(frequency.HighMinutes, (minutes + 1) / 2) : minutes);
    }

    internal static TimeSpan Interval(AuthorPriority? priority, CollectionFrequency frequency) => priority switch
    {
        AuthorPriority.High => TimeSpan.FromMinutes(frequency.HighMinutes),
        AuthorPriority.Low => TimeSpan.FromMinutes(frequency.LowMinutes),
        _ => TimeSpan.FromMinutes(frequency.NormalMinutes)
    };

    internal static string[] Due((Author Author, DateTimeOffset? LastComplete, AuthorBackfill? Backfill)[] authors,
        IReadOnlyDictionary<string, DateTimeOffset> attempted, string[] pending, DateTimeOffset now,
        CollectionFrequency? frequency = null, IReadOnlyDictionary<string, TimeSpan>? automatic = null)
    {
        frequency ??= CollectionFrequency.Default;
        var saved = pending.ToHashSet(StringComparer.Ordinal);
        return authors.Select(source =>
        {
            var priority = source.Author.Priority;
            var interval = priority is null && automatic?.TryGetValue(source.Author.Account, out var adjusted) == true
                ? adjusted : Interval(priority, frequency);
            var last = attempted.TryGetValue(source.Author.Account, out var observed) ? observed : (DateTimeOffset?)null;
            var continuing = saved.Contains(source.Author.Account) || (source.Backfill is not null && source.LastComplete is null);
            var due = last is { } checkedAt ? checkedAt + (continuing ? TimeSpan.FromMinutes(frequency.ContinueMinutes) : interval)
                : source.Backfill?.WindowEnd ?? now;
            return (source.Author.Account, Due: due, Order: Rank(priority));
        }).Where(row => row.Due <= now).OrderBy(row => row.Order).ThenBy(row => row.Due).ThenBy(row => row.Account, StringComparer.Ordinal)
            .Select(row => row.Account).ToArray();
    }
}
