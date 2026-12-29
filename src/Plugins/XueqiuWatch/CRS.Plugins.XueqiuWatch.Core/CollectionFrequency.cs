namespace CRS.Plugins.XueqiuWatch.Core;

public sealed record CollectionFrequency(int HighMinutes = 15, int NormalMinutes = 60,
    int LowMinutes = 90, int ContinueMinutes = 5, long Revision = 0)
{
    public int NewAuthorHistoryDays { get; init; } = WatchProtocol.NewAuthorHistoryDays;

    // 动态接口的平均速率上限。单批内仍按 2 秒间隔请求，额度只决定批与批之间的等待。
    // 可空：旧版桌面保存时不带此字段，Worker 保留原值，不重置为默认。
    // 平均约每 4 秒一页。旧版固定“30 页后停 5 分钟”实际约为每小时 290 页。
    public const int DefaultPagesPerHour = 900;
    public const int MinimumPagesPerHour = 60;
    public const int MaximumPagesPerHour = 1200;
    public int? TimelinePagesPerHour { get; init; }
    public int PagesPerHour => TimelinePagesPerHour ?? DefaultPagesPerHour;

    public static CollectionFrequency Default => new();

    public void Validate()
    {
        if (ContinueMinutes is < 5 or > 60 || HighMinutes is < 5 or > 1440 ||
            NormalMinutes is < 5 or > 1440 || LowMinutes is < 5 or > 1440 ||
            ContinueMinutes > HighMinutes || HighMinutes > NormalMinutes || NormalMinutes > LowMinutes ||
            NewAuthorHistoryDays is < 1 or > 365 || Revision < 0 ||
            TimelinePagesPerHour is < MinimumPagesPerHour or > MaximumPagesPerHour)
            throw new ArgumentException($"采集间隔须为 5–1440 分钟，续采须为 5–60 分钟，且续采 ≤ 重点 ≤ 普通 ≤ 低活跃；新作者历史回补范围须为 1–365 天；动态每小时页数须为 {MinimumPagesPerHour}–{MaximumPagesPerHour}。");
    }
}
