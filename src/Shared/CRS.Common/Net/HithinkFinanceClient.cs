using CRS.Timing;

namespace CRS.Common.Net;

/// <summary>仅保留已发布国家队插件使用的日期方法。新代码直接使用 BeijingClock。</summary>
public static class HithinkFinanceClient
{
    public static DateOnly BeijingDate(long unixMilliseconds) =>
        BeijingClock.DateFromUnixMilliseconds(unixMilliseconds);

    public static long BeijingMilliseconds(DateOnly date) =>
        BeijingClock.At(date, TimeOnly.MinValue).ToUnixTimeMilliseconds();
}
