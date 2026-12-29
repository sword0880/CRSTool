using CRS.Plugin.Abstractions;
using CRS.Plugin.Wpf;
using CRS.Plugins.NationalTeamWatch.Presentation;
namespace CRS.Plugins.NationalTeamWatch;
/// <summary>桌面入口只建立管道展示会话；不创建市场库、下载器或桌面计划任务。</summary>
public sealed class NationalTeamPluginEntry:ICrsPluginEntry
{
    public IPluginSession CreateSession(IPluginHostContext context)=>new NationalTeamUiSession(new PageTrace(context));
}
internal sealed class NationalTeamUiSession(PageTrace trace):IPluginSession,IPluginWpfSession
{
    private readonly CancellationTokenSource lifetime=new();
    private EtfViewModel? model;
    private EquityViewModel? equity;
    private IndustryResearchViewModel? industry;
    private IndexResearchViewModel? indices;
    private SouthboundViewModel? southbound;
    public ValueTask StartAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        WorkerEtfWorkspace CreateWorkspace() => new() { Trace = trace };
        var etfWorkspace=CreateWorkspace();
        model=new(etfWorkspace,etfWorkspace,etfWorkspace,etfWorkspace,lifetime.Token);
        equity=new(CreateWorkspace(),lifetime.Token);
        industry=new(CreateWorkspace(),lifetime.Token);
        indices=new(CreateWorkspace(),lifetime.Token);
        southbound=new(CreateWorkspace(),lifetime.Token);
        // 启动只注册页面；数据读取在页面打开后执行，不能占用宿主的启动期限。
        return ValueTask.CompletedTask;
    }
    public IReadOnlyList<PluginPageContribution> GetPages()=>[
        // 唯一主菜单入口；模块在工作台内按证据链分类，页面仅在选中时创建。
        new("national-team-workspace","国家队研究工作台",()=>new NationalTeamWorkspacePage(
            NationalTeamWorkspaceCatalog.Create(model!,equity!,industry!,indices!,southbound!)) { Trace = trace })
    ];
    public ValueTask StopAsync(CancellationToken token){lifetime.Cancel();return ValueTask.CompletedTask;}
    public ValueTask DisposeAsync(){lifetime.Cancel();southbound?.Cancel();lifetime.Dispose();model=null;equity=null;industry=null;indices=null;southbound=null;return ValueTask.CompletedTask;}
}
