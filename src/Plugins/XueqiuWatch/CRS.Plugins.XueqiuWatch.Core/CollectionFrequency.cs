namespace CRS.Plugins.XueqiuWatch.Core;

public sealed record CollectionFrequency(int HighMinutes = 15, int NormalMinutes = 60,
    int LowMinutes = 90, int ContinueMinutes = 5, long Revision = 0)
{
    public int NewAuthorHistoryDays { get; init; } = WatchProtocol.NewAuthorHistoryDays;

    public static CollectionFrequency Default => new();

    public void Validate()
    {
        if (ContinueMinutes is < 5 or > 60 || HighMinutes is < 5 or > 1440 ||
            NormalMinutes is < 5 or > 1440 || LowMinutes is < 5 or > 1440 ||
            ContinueMinutes > HighMinutes || HighMinutes > NormalMinutes || NormalMinutes > LowMinutes ||
            NewAuthorHistoryDays is < 1 or > 365 || Revision < 0)
            throw new ArgumentException("采集间隔须为 5–1440 分钟，续采须为 5–60 分钟，且续采 ≤ 重点 ≤ 普通 ≤ 低活跃；新作者历史回补范围须为 1–365 天。");
    }
}
