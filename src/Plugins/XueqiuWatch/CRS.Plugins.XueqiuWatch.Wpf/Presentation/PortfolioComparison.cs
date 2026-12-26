using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed record PortfolioComparison(DateOnly Day, decimal First, decimal Second)
{
    // 仅在双方都有观测值的日期，以共同首日为基点。缺失、重复日期都不做填补。
    internal static PortfolioComparison[] Align(PortfolioNav[] left, PortfolioNav[] right)
    {
        if (left.Concat(right).Any(n => n.Value <= 0) ||
            left.Select(n => n.Day).Distinct().Count() != left.Length ||
            right.Select(n => n.Day).Distinct().Count() != right.Length) return [];
        var pairs = left.Join(right, l => l.Day, r => r.Day, (l, r) => (l, r)).OrderBy(p => p.l.Day).ToArray();
        if (pairs.Length < 2) return [];
        decimal Return(decimal now, decimal start) => (now / start - 1m) * 100m;
        return pairs.Select(p => new PortfolioComparison(p.l.Day,
            Return(p.l.Value, pairs[0].l.Value), Return(p.r.Value, pairs[0].r.Value))).ToArray();
    }
}
