using System.Text.RegularExpressions;
using CRS.Domain;

namespace CRS.Application.Abstractions;

/// <summary>保险库中的 IBKR Flex 访问配置。ToString 不含令牌，避免进入日志或异常文本。</summary>
public sealed record IbkrFlexCredential(string QueryId, string Token, DateOnly? DeclaredExpiry, DateTimeOffset UpdatedAt)
{
    public override string ToString() => $"IbkrFlexCredential {{ QueryId={QueryId}, DeclaredExpiry={DeclaredExpiry} }}";
    /// <summary>界面状态只给到是否保存、到期提示与查询 ID，不回显令牌。</summary>
    public IbkrFlexStatus Status(DateOnly today) => new(true, QueryId, DeclaredExpiry,
        DeclaredExpiry is { } d && d < today, DeclaredExpiry is { } e && e >= today && e.DayNumber - today.DayNumber <= 14);
}

public sealed record IbkrFlexStatus(bool Saved, string QueryId, DateOnly? DeclaredExpiry, bool Expired, bool ExpiresSoon)
{
    public static IbkrFlexStatus None { get; } = new(false, "", null, false, false);
}

/// <summary>保存请求：Token 为空表示保留原令牌；Clear 删除本机副本（不会在 IBKR 侧作废令牌）。</summary>
public sealed record IbkrFlexEdit(string QueryId, string? Token, DateOnly? DeclaredExpiry, bool Clear = false)
{
    public override string ToString() => $"IbkrFlexEdit {{ QueryId={QueryId}, Clear={Clear} }}";

    public static string ValidQueryId(string value)
    {
        var id = value.Trim();
        return Regex.IsMatch(id, "^[0-9]{1,20}$") ? id : throw new CrsException("查询 ID 须为数字。");
    }

    /// <summary>Flex 令牌为数字或字母数字串；拒绝空白与控制字符，防止拼进查询串后改变请求。</summary>
    public static string ValidToken(string value)
    {
        var token = value.Trim();
        return Regex.IsMatch(token, "^[A-Za-z0-9]{8,128}$") ? token : throw new CrsException("服务令牌格式无效，请从 IBKR 门户重新复制。");
    }
}
