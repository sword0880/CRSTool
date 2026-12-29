using CRS.Domain;

namespace CRS.Application;

/// <summary>查询日闭区间。无成交的完整响应也占一个区间，不能用成交首末日推断覆盖。</summary>
public sealed record TransactionWindow(DateOnly From,DateOnly To)
{
    public override string ToString() => $"{From:yyyy-MM-dd} 至 {To:yyyy-MM-dd}";
}

/// <summary>保存在账户快照中，随成交原子提交。分区区分 Flex 模板、富途授权修订与市场集合。</summary>
public sealed record TransactionCoverage(string Partition, TransactionWindow[] Windows, DateTimeOffset Checked)
{
    public static TransactionCoverage? Merge(TransactionCoverage? saved,TransactionCoverage? next)
    {
        if (next==null) return saved;
        var ranges=new List<TransactionWindow>();
        var previous=saved?.Partition==next.Partition?saved.Windows:[];
        foreach (var w in previous.Concat(next.Windows).OrderBy(w=>w.From))
        {
            if (w.From>w.To) throw new CrsException("成交同步区间无效。");
            if (ranges.Count==0 || ranges[^1].To.DayNumber+1<w.From.DayNumber) ranges.Add(w);
            else if (ranges[^1].To<w.To) ranges[^1]=ranges[^1] with {To=w.To};
        }
        return next with {Windows=ranges.ToArray()};
    }

    public static TransactionWindow Recent(DateOnly from,DateOnly end)
    {
        if (from.Year<2000 || from>end) throw new CrsException("同步起点须在 2000 年至可查询截止日之间。");
        return new(from>end.AddDays(-2)?from:end.AddDays(-2),end);
    }

    // 首段单独回看最近三天。其余区间按空洞倒序切分，重试时跳过已提交的整段。
    public static TransactionWindow[] Plan(TransactionCoverage? saved,string partition,DateOnly from,DateOnly end,int chunkDays)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkDays);
        var head=Recent(from,end);
        var result=new List<TransactionWindow>{head};
        var cursor=head.From.AddDays(-1);
        void Fill(DateOnly lower)
        {
            while (cursor>=lower)
            {
                var start=DateOnly.FromDayNumber(Math.Max(lower.DayNumber,cursor.DayNumber-chunkDays+1));
                result.Add(new(start,cursor));
                cursor=start.AddDays(-1);
            }
        }
        if (saved?.Partition==partition)
            foreach (var range in saved.Windows.OrderByDescending(x=>x.To))
            {
                if (cursor<from || range.To<from) break;
                if (range.From>cursor) continue;
                if (range.To<cursor) Fill(range.To.AddDays(1));
                cursor=range.From.AddDays(-1);
            }
        Fill(from);
        return result.ToArray();
    }

    public static AccountSnapshot CheckFlex(AccountSnapshot[] reports,string account,TransactionWindow requested)
    {
        var matches=reports.Where(x=>x.Source=="Activity Flex" && x.Key==account).Take(2).ToArray();
        if (matches.Length!=1) throw new CrsException("IBKR 未返回所选账户的唯一报表，已保留缺口。");
        var report=matches[0];
        if (report.From!=requested.From || report.To!=requested.To)
            throw new CrsException($"IBKR 实际返回 {report.From:yyyy-MM-dd} 至 {report.To:yyyy-MM-dd}，未按请求返回，已保留缺口。");
        if (!report.ExecutionSection)
            throw new CrsException("IBKR 报表缺少成交执行明细，请核对 Trades / EXECUTION 模板。");
        return report;
    }
}
