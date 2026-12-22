using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

// Targets are eligibility intervals, not promises: the upstream request budget is never increased.
internal static class LargeAuthorSchedule
{
    internal const int Threshold = 54;
    internal static TimeSpan Interval(AuthorPriority? priority) => priority switch
    {
        AuthorPriority.High => TimeSpan.FromHours(1),
        AuthorPriority.Low => TimeSpan.FromHours(12),
        _ => TimeSpan.FromHours(4)
    };

    internal static string[] Due((Author Author, DateTimeOffset? LastComplete, AuthorBackfill? Backfill)[] authors,
        IReadOnlyDictionary<string, DateTimeOffset> attempted, string[] pending, DateTimeOffset now)
    {
        var saved = pending.ToHashSet(StringComparer.Ordinal);
        return authors.Select(source =>
        {
            var priority = source.Author.Priority;
            var interval = Interval(priority);
            var last = attempted.TryGetValue(source.Author.Account, out var observed) ? observed : (DateTimeOffset?)null;
            var due = last is { } checkedAt ? checkedAt + (saved.Contains(source.Author.Account) || source.Backfill is not null ? TimeSpan.FromMinutes(5) : interval)
                : (source.Backfill?.WindowEnd ?? now) - (TimeSpan.FromHours(12) - interval);
            return (source.Author.Account, Due: due);
        }).Where(row => row.Due <= now).OrderBy(row => row.Due).ThenBy(row => row.Account, StringComparer.Ordinal)
            .Select(row => row.Account).ToArray();
    }
}
