using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;

internal static class PortfolioImportRecoveryChecks
{
    private sealed class Control(CancellationTokenSource disconnect, CancellationTokenSource retry, string mode) : IBackgroundControl
    {
        internal readonly List<string> Attempts = [];
        internal readonly Dictionary<string,PortfolioHeader> Saved = [];
        internal int Syncs;

        public Task<BackgroundResponse> HandleAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
        {
            Task<BackgroundResponse> Respond(string code, PortfolioPage? page=null) =>
                Task.FromResult(new BackgroundResponse(WorkerProtocol.Version,request.RequestId,code,
                    Payload:page is null ? null : WatchProtocol.Encode(new WatchReply {Portfolio=page})));
            if(request.PluginId!=WatchProtocol.PluginId) throw new InvalidDataException();
            if(request.Command=="RunNow" && request.JobId==PortfolioCommand.SyncJob && request.QueueIfRunning)
            {
                Syncs++;
                if(mode=="sync-lost") retry.Cancel();
                return Respond("Accepted");
            }
            if(request.Command!=WorkerProtocol.PrivatePluginData || request.Payload is null ||
                WatchProtocol.Decode<WatchRequest>(request.Payload) is not {Operation:"portfolio",Portfolio:{} command})
                throw new InvalidDataException();
            if(command.Action=="list") return Respond("Ok",new([]));
            if(command.Action!="preview") throw new InvalidDataException();
            Attempts.Add(command.Symbol);
            if(Attempts.Count==3 && mode=="forbidden") return Respond("Forbidden");
            var created=Saved.TryAdd(command.Symbol,new(command.Symbol,Guid.NewGuid(),Queued:true));
            // 第二项已写入合成目录，主动关停本轮隔离服务，客户端收不到该项回执。
            if(Attempts.Count==2) disconnect.Cancel();
            return Respond("Ok",new([Saved[command.Symbol]],Created:created,
                RestrictedUntil:Attempts.Count==3 && mode=="restricted" ? DateTimeOffset.UtcNow.AddHours(1) : null));
        }
    }

    internal static async Task RunAsync(string path)
    {
        var assembly=Assembly.LoadFrom(Path.GetFullPath(path));
        foreach(var mode in new[]{"normal","restricted","forbidden","sync-lost"})
            await CheckAsync(assembly,mode);
    }

    private static async Task CheckAsync(Assembly assembly,string mode)
    {
        using var first=new CancellationTokenSource();
        using var second=new CancellationTokenSource();
        var pipe="CRS.PortfolioRecovery."+Guid.NewGuid().ToString("N");
        var backend=new Control(first,second,mode);
        var server=new BackgroundPipeServer(backend,pipe).RunAsync(first.Token);
        const BindingFlags flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
        object Make(Type type,params object?[] args)=>Activator.CreateInstance(type,flags,null,args,null)!;
        var client=Make(assembly.GetType("CRS.Plugins.XueqiuWatch.Wpf.WorkerWatchClient",true)!,new BackgroundPipeClient(pipe));
        var type=assembly.GetType("CRS.Xueqiu.Settings.WatchSettingsWindow",true)!;
        var window=(Window)Make(type,null,client,CancellationToken.None,"港股",true);
        T Find<T>(string key) where T:FrameworkElement => (T)window.FindName(key);
        async Task Idle()
        {
            await window.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var end=Environment.TickCount64+7000;
            while(!Find<Grid>("SettingsBody").IsEnabled)
            {
                if(Environment.TickCount64>end) throw new TimeoutException("组合管理未恢复可操作状态");
                await Task.Delay(20);
            }
        }
        async Task StopServer()
        {
            try { await server; } catch(OperationCanceledException) {}
        }
        try
        {
            window.ShowActivated=false;
            window.ShowInTaskbar=false;
            window.Opacity=0;
            window.Show();
            await Idle();
            // 在文件选择和解析之后接入两行合成预览，后续走窗口原按钮与正式管道客户端。
            var field=type.GetField("pendingImport",flags)!;
            var rowType=field.FieldType.GetElementType()!;
            var rows=Array.CreateInstance(rowType,2);
            for(var i=0;i<2;i++) rows.SetValue(Make(rowType,i+2,$"ZH00000{i+1}","","可添加"),i);
            field.SetValue(window,rows);
            var grid=Find<DataGrid>("ImportPreview");
            grid.ItemsSource=rows;
            Find<FrameworkElement>("ManageBody").Visibility=Visibility.Collapsed;
            var panel=Find<Border>("ImportPanel");
            panel.Visibility=Visibility.Visible;
            var commit=WatchEditorChecks.Elements<Button>(panel).Single(b=>Equals(b.Content,"导入勾选项"));
            async Task Submit()
            {
                if(!commit.IsEnabled || !commit.IsVisible) throw new Exception("导入按钮不可用");
                commit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle();
            }
            await Submit();
            bool Selected(int index)=>(bool)rowType.GetProperty("Selected")!.GetValue(grid.Items[index])!;
            if(!first.IsCancellationRequested || backend.Saved.Count!=2 || !panel.IsVisible || Selected(0) || !Selected(1) ||
                backend.Syncs!=0 || !Find<TextBlock>("ImportSummary").Text.Contains("未确认 1 行"))
                throw new Exception("断线后应仅保留未收到回执的行待重试");
            await StopServer();
            server=new BackgroundPipeServer(backend,pipe).RunAsync(second.Token);
            await Submit();
            var feedback=Find<TextBlock>("Feedback").Text;
            if(panel.IsVisible || !backend.Attempts.SequenceEqual(new[]{"ZH000001","ZH000002","ZH000002"}) ||
                backend.Saved.Count!=2 || backend.Syncs!=(mode is "normal" or "sync-lost"?1:0))
                throw new Exception($"组合重试 {mode}，请求 {backend.Attempts.Count}，同步 {backend.Syncs}，{feedback}");
            if(mode=="forbidden")
            {
                if(grid.Items.Count!=0 || Find<DataGrid>("ManageList").Items.Count!=0 || !feedback.Contains("权限"))
                    throw new Exception("拒绝访问后仍显示旧名单或预览");
            }
            else if(!feedback.Contains("已添加 1 个预览") || !feedback.Contains("1 个已有组合") ||
                Find<DataGrid>("ManageList").Items.Count!=2)
                throw new Exception("重试后未累计已确认的导入结果："+feedback);
            if(mode=="restricted" && !feedback.Contains("同步受限") ||
               mode=="sync-lost" && (!second.IsCancellationRequested || !feedback.Contains("同步未确认")))
                throw new Exception("导入和同步的状态提示有误："+feedback);
            Console.WriteLine($"PASS 组合导入 {mode}，回包前断管，重试仅提交第二行，同步 {backend.Syncs} 次。");
        }
        finally
        {
            first.Cancel();
            second.Cancel();
            await StopServer();
            window.Close();
        }
    }
}
