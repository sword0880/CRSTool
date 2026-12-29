using System.ComponentModel;
using System.Windows;
using CRS.DesktopClient.ViewModels;
using Wpf.Ui.Controls;

namespace CRS.DesktopClient.Views;

public partial class SettingsWindow : FluentWindow
{
    internal void SelectAccount(string broker) => FinancialDataSection.SelectAccount(broker);
    private bool locking;
    public bool RequiresPhoneEnrollment {get;private set;}
    public void AttachBackup(DatabaseBackupViewModel model)=>StorageSection.AttachBackup(model);
    private void StorageModeChanged()
    {
        var normal=StorageSection.NormalMode;
        NavigationPane.IsEnabled=SaveSettingsButton.IsEnabled=normal;
        ToggleSettingsNavigation.IsEnabled=normal;
        if(!normal && !StorageSection.BackupBusy) SectionContentScroll.ScrollToTop();
    }
    private void OnPhoneEnrollmentRequired() {RequiresPhoneEnrollment=true; Close();}
    public SettingsWindow(SettingsViewModel model)
    {
        InitializeComponent(); DataContext=model; StorageSection.ModeChanged+=StorageModeChanged; Closing+=OnClosing; model.SecurityInputsCleared+=ClearSecurityInputs;
        // 新分类从顶部开始阅读；只改变视口，不重建表单或清除待保存字段。
        model.PropertyChanged+=OnModelPropertyChanged;
        model.DatabasePasswordCleared += StorageSection.ClearPassword;
        Closed += (_, _) =>
        {
            model.TestDatabaseCommand.Cancel();
            model.DatabasePasswordCleared -= StorageSection.ClearPassword;
            StorageSection.ClearPassword();
        };
        model.PhoneEnrollmentRequired+=OnPhoneEnrollmentRequired;
        model.DocumentInputsCleared+=ClearDocumentInputs;
        model.EmailInputCleared+=ClearEmailInput;
        model.DingTalk.InputsCleared+=ClearDingTalkInputs;
        model.WeChat.InputsCleared+=ClearWeChatInputs;
        Loaded+=async (_,_)=>{if(model.SelectedSection?.Key=="logging")await model.LoadWorkerLogSettingsAsync();await model.CheckHelloAvailabilityAsync();await model.LoadEmailSettingsAsync();await model.LoadWebhookSettingsAsync();};
        Closed+=(_,_)=> {StorageSection.ModeChanged-=StorageModeChanged;StorageSection.Shutdown();model.PropertyChanged-=OnModelPropertyChanged;model.EmailInputCleared-=ClearEmailInput;model.DocumentInputsCleared-=ClearDocumentInputs;model.PhoneEnrollmentRequired-=OnPhoneEnrollmentRequired; model.SecurityInputsCleared-=ClearSecurityInputs; model.ClearSecurityInputs(); ClearSecurityInputs();ClearEmailInput();};
    }
    private async void OnModelPropertyChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName!=nameof(SettingsViewModel.SelectedSection))return;
        SectionContentScroll.ScrollToTop();
        if(sender is SettingsViewModel model && model.SelectedSection?.Key=="logging")await model.LoadWorkerLogSettingsAsync();
    }
    private void ToggleNavigation(object sender, RoutedEventArgs e)
    {
        var expand = NavigationPane.Visibility != Visibility.Visible;
        NavigationPane.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ((Wpf.Ui.Controls.SymbolIcon)ToggleSettingsNavigation.Content).Symbol = expand
            ? Wpf.Ui.Controls.SymbolRegular.PanelLeftContract20 : Wpf.Ui.Controls.SymbolRegular.PanelLeftExpand20;
        var label = expand ? "收起设置目录" : "展开设置目录";
        ToggleSettingsNavigation.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(ToggleSettingsNavigation, label);
    }

    private void OnSectionSelected(object sender,RoutedPropertyChangedEventArgs<object> e)
    {
        if(DataContext is not SettingsViewModel model)return;
        // 点击分组直接进入首个子页；键盘和鼠标都沿用 TreeView 的标准导航。
        if(e.NewValue is SettingsSection section)model.SelectedSection=section;
        else if(e.NewValue is SettingsGroup group)
        {
            group.IsSelected=false;model.SelectedSection=group.Children.FirstOrDefault();
            if(model.SelectedSection is {} first)first.IsSelected=true;
        }
    }
    // 子视图各自保管 PasswordBox，窗口仍是敏感输入清理的唯一调度入口。
    private void ClearSecurityInputs() {SecuritySection.ClearInputs();DocumentsSection.ClearInputs();AiModelSection.ClearInputs();VpnSection.ClearInputs();FinancialDataSection.ClearInputs();}
    private void ClearDocumentInputs()=>DocumentsSection.ClearInputs();
    private void ClearEmailInput()=>NotificationsSection.ClearInputs();
    private void ClearDingTalkInputs()=>DingTalkSection.ClearInputs();
    private void ClearWeChatInputs()=>WeChatSection.ClearInputs();
    /// <summary>系统锁定关闭设置窗口时清理凭证，允许中断普通的忙碌关闭门槛。</summary>
    public void AbortForLock() {locking=true; ((SettingsViewModel)DataContext).ClearSecurityInputs(); Close();}
    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        if (Owner is MainWindow workspace)
            await workspace.RunDesktopUpdateAsync(this);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        var model=(SettingsViewModel)DataContext;e.Cancel=!locking&&(StorageSection.BackupBusy||model.State.IsBusy||model.DingTalk.Busy||model.WeChat.Busy||model.WorkerLogSettingsBusy);
        // 关闭设置或锁定工作区时，取消模型测试并清空尚未保存的密钥。
        if (!e.Cancel) { model.AiModels.CancelPending(); AiModelSection.ClearInputs(); }
        if(!e.Cancel){model.Cleanup.StopWaiting();model.DingTalk.InputsCleared-=ClearDingTalkInputs;model.WeChat.InputsCleared-=ClearWeChatInputs;ClearDingTalkInputs();ClearWeChatInputs();}
    }
}
