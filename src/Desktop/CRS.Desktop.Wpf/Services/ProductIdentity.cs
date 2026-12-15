namespace CRS.DesktopClient.Services;

/// <summary>集中定义面向用户的产品名称，窗口标题与启动提示保持一致。</summary>
public static class ProductIdentity
{
    public const string Name="小财牛";
    public const string Slogan="财富有数，投资有度";
    public const string SecurityAccessTitle=Name+" · 安全访问";
    public static string VersionLabel => $"版本 {DesktopUpdateService.CurrentVersion}";
}
