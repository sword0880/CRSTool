namespace CRS.Plugins.XueqiuWatch.Core;

public enum CollectionState { Abnormal, Delayed, Running, Backfill, Waiting, Normal, Paused }

public sealed record CollectionMonitorFilter(string Search = "", CollectionState? State = null,
    AuthorPriority? Priority = null, int Offset = 0, int PageSize = 50);

public sealed record CollectionMonitorRow(string Account, string Name, AuthorPriority Priority,
    CollectionState State, DateTimeOffset? LastAttempt, DateTimeOffset? LastSucceeded, DateTimeOffset? EligibleAt,
    int TodayCount, string? TimelineState, int? HttpStatus, DateTimeOffset? RetryAt, bool BackfillPending, int Pages);

public sealed record CollectionStateCount(CollectionState State, int Count);

public sealed record CollectionMonitorPage(CollectionMonitorRow[] Rows, int Total, CollectionStateCount[] Counts,
    DateTimeOffset SnapshotAt, DateTimeOffset? LastSucceeded, bool PriorityScheduling, DateTimeOffset? RestrictedUntil,
    string? RestrictionReason)
{
    // 按当前目标间隔估算：每位启用作者每次检查至少读一页，不含历史回补。旧 Worker 不返回时为 null。
    public double? DemandPagesPerHour { get; init; }
    public int? SupplyPagesPerHour { get; init; }
}
