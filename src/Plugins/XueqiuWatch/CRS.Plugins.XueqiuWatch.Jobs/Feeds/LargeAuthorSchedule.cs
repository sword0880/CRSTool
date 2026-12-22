using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

// Targets are eligibility intervals, not promises: the upstream request budget is never increased.
internal static class LargeAuthorSchedule
{
    internal const int Threshold = 54;
    internal static bool Applies(int authorCount, CollectionFrequency frequency) =>
        authorCount > Threshold || frequency.Revision > 0;

    internal static TimeSpan Interval(AuthorPriority? priority, CollectionFrequency frequency) => priority switch
    {
        AuthorPriority.High => TimeSpan.FromMinutes(frequency.HighMinutes),
        AuthorPriority.Low => TimeSpan.FromMinutes(frequency.LowMinutes),
        _ => TimeSpan.FromMinutes(frequency.NormalMinutes)
    };

    internal static string[] Due((Author Author, DateTimeOffset? LastComplete, AuthorBackfill? Backfill)[] authors,
        IReadOnlyDictionary<string, DateTimeOffset> attempted, string[] pending, DateTimeOffset now,
        CollectionFrequency? frequency = null)
    {
        frequency ??= CollectionFrequency.Default;
        var saved = pending.ToHashSet(StringComparer.Ordinal);
        return authors.Select(source =>
        {
            var priority = source.Author.Priority;
            var interval = Interval(priority, frequency);
            var last = attempted.TryGetValue(source.Author.Account, out var observed) ? observed : (DateTimeOffset?)null;
            var due = last is { } checkedAt ? checkedAt + (saved.Contains(source.Author.Account) || source.Backfill is not null ? TimeSpan.FromMinutes(frequency.ContinueMinutes) : interval)
                : (source.Backfill?.WindowEnd ?? now) - (TimeSpan.FromMinutes(frequency.LowMinutes) - interval);
            return (source.Author.Account, Due: due);
        }).Where(row => row.Due <= now).OrderBy(row => row.Due).ThenBy(row => row.Account, StringComparer.Ordinal)
            .Select(row => row.Account).ToArray();
    }
}
