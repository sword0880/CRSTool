using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.DesktopClient.Services;

namespace CRS.DesktopClient.ViewModels;

public sealed partial class DataCleanupViewModel
{
    internal Func<SetupRetention> Retention {get;init;}=SetupRetention.Current;
    private SetupPlan? setupPlan;
    private bool policyLoaded;
    [ObservableProperty] private int setupAge=30;
    [ObservableProperty] private int setupKeep=2;
    [ObservableProperty] private int setupGrace=7;
    [ObservableProperty] private string setupStatus="请先读取本机策略。未登记的历史安装包不会被删除。";
    [ObservableProperty,NotifyCanExecuteChangedFor(nameof(ApplySetupPlanCommand))]
    private bool setupConfirmed;
    [ObservableProperty,NotifyCanExecuteChangedFor(nameof(PreviewSetupsCommand)),
        NotifyCanExecuteChangedFor(nameof(SaveSetupPolicyCommand)),NotifyCanExecuteChangedFor(nameof(ApplySetupPlanCommand))]
    private bool setupBusy;
    public int[] AgeOptions=>[7,14,30,60,90,180,365];
    public int[] KeepOptions=>[2,3,4,5,6,7,8,9,10];
    public int[] GraceOptions=>[7,14,30,60,90];
    public bool EditingSetupPolicy=>policyLoaded && !SetupBusy;
    public string[] SetupActions=>setupPlan?.Items.Select(x=>x.Description).ToArray()??[];
    private SetupPolicy Options=>new(SetupAge,SetupKeep,SetupGrace);
    private bool CanPreviewSetups()=>!SetupBusy;
    private bool CanApplySetups()=>EditingSetupPolicy && SetupConfirmed && setupPlan is {Items.Count:>0} && Options==setupPlan.Policy;
    private bool CanSavePolicy()=>EditingSetupPolicy;

    partial void OnSetupBusyChanged(bool value)=>OnPropertyChanged(nameof(EditingSetupPolicy));
    partial void OnSetupAgeChanged(int value)=>InvalidateSetup();
    partial void OnSetupKeepChanged(int value)=>InvalidateSetup();
    partial void OnSetupGraceChanged(int value)=>InvalidateSetup();
    private void InvalidateSetup()
    {
        setupPlan=null;
        SetupConfirmed=false;
        OnPropertyChanged(nameof(SetupActions));
        ApplySetupPlanCommand.NotifyCanExecuteChanged();
        SetupStatus="策略改动仅在保存后生效，请保存并重新预览。";
    }

    private async Task RunSetupAsync(Func<SetupRetention,Task> action)
    {
        if(SetupBusy)return;
        InvalidateSetup();
        SetupBusy=true;
        SetupStatus="正在核对本机安装包及恢复引用…";
        try { await action(Retention()); }
        catch(OperationCanceledException){SetupStatus="已停止，重新预览将核对未完成操作。";}
        catch(Exception ex) when(SetupRetention.Unavailable(ex))
        {SetupStatus="维护未完成，请检查占用、权限或回执，重新预览后核对。";}
        finally{SetupBusy=false;}
    }

    [RelayCommand(CanExecute=nameof(CanPreviewSetups),IncludeCancelCommand=true)]
    private Task PreviewSetupsAsync(CancellationToken token)=>RunSetupAsync(async service=>
    {
        var plan=await Task.Run(()=>service.Preview(token),token);
        token.ThrowIfCancellationRequested();
        SetupAge=plan.Policy.Days;
        SetupKeep=plan.Policy.Keep;
        SetupGrace=plan.Policy.Grace;
        policyLoaded=true;
        setupPlan=plan;
        SetupStatus=plan.Summary;
        OnPropertyChanged(nameof(SetupActions));
    });

    [RelayCommand(CanExecute=nameof(CanSavePolicy))]
    private Task SaveSetupPolicyAsync()
    {
        if(!CanSavePolicy())return Task.CompletedTask;
        var policy=Options;
        return RunSetupAsync(async service=>
        {
            await Task.Run(()=>service.SavePolicy(policy));
            SetupStatus="已保存当前用户的安装包策略，未执行清理。请重新预览。";
        });
    }

    [RelayCommand(CanExecute=nameof(CanApplySetups))]
    private Task ApplySetupPlanAsync(CancellationToken token)
    {
        if(!CanApplySetups())return Task.CompletedTask;
        var plan=setupPlan!;
        return RunSetupAsync(async service=>
        {
            var done=await Task.Run(()=>service.Execute(plan,token),token);
            SetupStatus=$"已处理 {done} 项，跳过或结果未确认 {plan.Items.Count-done} 项。请重新盘点。";
        });
    }
}
