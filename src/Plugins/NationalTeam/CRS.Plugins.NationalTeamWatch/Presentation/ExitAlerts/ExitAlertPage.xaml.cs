using System.Windows.Controls;
using System.Windows;
namespace CRS.Plugins.NationalTeamWatch.Presentation;

/// <summary>只绑定视图及打开经白名单核验的官方HTTPS原件。</summary>
public partial class ExitAlertPage:UserControl
{
    public ExitAlertPage():this(true){}
    public ExitAlertPage(bool loadOnStart)
    {
        InitializeComponent();
        if(!loadOnStart)return;

        // 宿主可能提前加载隐藏页签。等预警页面首次可见再取概览，避免挤占当前 ETF 查询。
        ExitAlertViewModel? loadedModel=null;
        async Task RefreshWhenVisibleAsync()
        {
            if(!IsLoaded||!IsVisible||DataContext is not ExitAlertViewModel model||ReferenceEquals(loadedModel,model))return;
            loadedModel=model;
            if(!model.Busy)await model.RefreshCommand.ExecuteAsync(null);
        }
        Loaded+=async(_,_)=>await RefreshWhenVisibleAsync();
        IsVisibleChanged+=async(_,_)=>await RefreshWhenVisibleAsync();
        DataContextChanged+=async(_,_)=>await RefreshWhenVisibleAsync();
        Unloaded+=(_,_)=>loadedModel=null;
    }
    private void OnOpenSource(object sender,System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        if(e.Uri is {IsAbsoluteUri:true,Scheme:"https",IsDefaultPort:true,UserInfo:""} uri
            &&(Domain.OfficialEquityDocuments.IsAllowed(uri)&&!Domain.OfficialEquityDocuments.IsReviewedIssuer(uri)
                ||uri.Host is "query.sse.com.cn" or "www.sse.com.cn" or "www.szse.cn"))
        {System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});e.Handled=true;}
    }
}
