using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;

namespace CRS.DesktopClient.ViewModels;

/// <summary>设置分类目录仅描述展示与检索，业务保存仍使用原有应用接口。</summary>
public sealed partial class SettingsSection(string key,string group,string title,string description,string keywords):ObservableObject
{
    public string Key {get;}=key;
    public string Group {get;}=group;
    public string Title {get;}=title;
    public string Description {get;}=description;
    public string Keywords {get;}=keywords;
    public string Breadcrumb=>$"所有设置  >  {Group}  >  {Title}";
    [ObservableProperty] private bool isSelected;
}

/// <summary>目录分组只包含已经实现的页面，后续通知渠道可直接登记为同级子页。</summary>
public sealed partial class SettingsGroup(string title,IReadOnlyList<SettingsSection> children):ObservableObject
{
    public string Title {get;}=title;
    public IReadOnlyList<SettingsSection> Children {get;}=children;
    [ObservableProperty] private bool isSelected;
}

public partial class SettingsViewModel
{
    // 新分类在此登记标题、说明和检索词；分类切换不重新加载表单，保留未保存的输入。
    public IReadOnlyList<SettingsSection> Sections {get;} =
    [
        new("storage","数据管理","数据库与备份","管理工作区数据库、本机保险库、备份与恢复。","数据 存储 目录 路径 加密 备份 恢复 SQLite PostgreSQL 连接"),
        new("cleanup","数据管理","存储维护中心","盘点用户资料、程序与后台存储，核对保留策略和清理范围。","运行资料清理 缓存 垃圾 空间 ProgramData 维护 快照 备份"),
        new("security","安全","登录与验证","管理当前保险库的登录验证方式。","安全 手机 Windows Hello PIN 指纹 人脸 主密码 验证码"),
        new("documents","安全","文档加密","统一管理文档导出与解密所用的密码。","文档 导出 密码 解密"),
        new("financial-data","网络","金融数据源","配置行情数据源和投资账户只读连接。","IBKR 盈透证券 Flex 服务令牌 Query ID 账户 同花顺 富途 Futu AppKey 港股 美股 行情 Financial API Key ETF 指数"),
        new("vpn","网络","VPN","管理 Worker 任务和 AI 模型共用的 VPN 订阅。","VPN Mihomo 代理 订阅 节点 网络"),
        // AI 模型使用独立保存流程，并可按供应商名直接检索。
        new("ai-models","AI","AI 模型","配置公开 ETF 研究助手的默认模型。","模型 人工智能 供应商 DeepSeek OpenAI 小米 MiMo Claude Anthropic API Key"),
        new("notifications","通知渠道","邮件","配置后台通知使用的邮件发送渠道。","邮件 SMTP 授权码 密码 收件 发件 通知 端口 TLS STARTTLS SSL 服务器"),
        new("dingtalk","通知渠道","钉钉","配置钉钉群机器人通知。","钉钉 机器人 Token 加签 通知"),
        new("wechat","通知渠道","个人微信","通过 PushPlus 服务接收个人微信提醒。","微信 PushPlus Token 个人 通知"),
        new("logging","运行与诊断","日志","调整桌面日志和后台服务日志的保留规则。","桌面日志 后台日志 服务日志 级别 归档 天数 调试 Debug"),
        new("about","运行与诊断","关于","解锁后会自动检查桌面新版。下载完成后，可在此确认安装。","小财牛 CRS 桌面 客户端 版本 更新")
    ];
    public ObservableCollection<SettingsSection> VisibleSections {get;}=[];
    public ObservableCollection<SettingsGroup> NavigationGroups {get;}=[];
    [ObservableProperty] private SettingsSection? selectedSection;
    [ObservableProperty] private string sectionSearch="";
    public bool NoSectionMatches=>VisibleSections.Count==0;
    public bool HasSelectedSection=>SelectedSection is not null;

    private void InitializeNavigation()=>FilterSections();
    partial void OnSectionSearchChanged(string value)=>FilterSections();
    partial void OnSelectedSectionChanged(SettingsSection? value)
    {
        foreach(var section in Sections)section.IsSelected=section==value;
        OnPropertyChanged(nameof(HasSelectedSection));
    }
    private void FilterSections()
    {
        var previous=SelectedSection;
        var terms=SectionSearch.Split(' ',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var matches=Sections.Where(section=>terms.All(term=>
            (section.Group+" "+section.Title+" "+section.Description+" "+section.Keywords).Contains(term,StringComparison.OrdinalIgnoreCase))).ToArray();
        VisibleSections.Clear();foreach(var section in matches)VisibleSections.Add(section);
        NavigationGroups.Clear();foreach(var group in matches.GroupBy(section=>section.Group))NavigationGroups.Add(new(group.Key,group.ToArray()));
        // 零匹配时清空右侧，避免把上一分类误认为搜索结果；清除搜索不会丢失表单内容。
        SelectedSection=matches.Contains(previous)?previous:matches.FirstOrDefault();
        OnPropertyChanged(nameof(NoSectionMatches));
    }
}
