using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Application.Abstractions;
using CRS.AI.Models;
using CRS.DesktopClient.ViewModels.AI;

namespace CRS.DesktopClient.ViewModels;

/// <summary>设置窗口只收集选项，持久化和路径校验交给后台。</summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly IDesktopSettingsService service;
    private readonly IVaultService? vault;
    internal IVaultService? AccountVault => vault;
    internal event Action? FlexChanged;
    internal void NotifyFlexChanged() => FlexChanged?.Invoke();
    public WorkspaceState State { get; }
    public DataCleanupViewModel Cleanup{get;}
    public AiModelSettingsViewModel AiModels { get; }
    [ObservableProperty] private string databaseDirectory = "";
    [ObservableProperty] private string logDirectory = "";
    [ObservableProperty] private bool loggingEnabled;
    [ObservableProperty] private string logLevel = "Info";
    [ObservableProperty] private int logRetentionFiles;
    [ObservableProperty] private int logFileSizeMb;
    // 登录方式只保留一个权威值；单选按钮的组内取消选中不能反向切换另一属性。
    public bool PhoneVerificationEnabled {get=>!WindowsHelloEnabled;set=>WindowsHelloEnabled=!value;}
    [ObservableProperty,NotifyPropertyChangedFor(nameof(PhoneVerificationEnabled))] private bool windowsHelloEnabled;
    [ObservableProperty,NotifyCanExecuteChangedFor(nameof(SelectWindowsHelloCommand))] private bool windowsHelloAvailable;
    [ObservableProperty] private string securityMessage="手机验证与 Windows Hello 只能选择一种；未配置 Windows Hello 时只能使用手机验证。";
    public bool SecuritySettingsAvailable=>vault is {IsUnlocked:true};
    public bool ShowPhoneCode=>vault is {IsUnlocked:true,UsesWindowsHello:false};
    public event Action? PhoneEnrollmentRequired;
    private bool savedWindowsHelloEnabled;
    public bool HasLoginMethodChanges=>SecuritySettingsAvailable && WindowsHelloEnabled!=savedWindowsHelloEnabled;
    partial void OnWindowsHelloEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(HasLoginMethodChanges));
        SecurityMessage=HasLoginMethodChanges
            ? $"尚未保存：已选择{(value?" Windows Hello":"手机验证")}。请填写确认凭证并点击“保存设置”；当前仍使用{(savedWindowsHelloEnabled?" Windows Hello":"手机验证")}。"
            : value?"当前使用 Windows Hello，进入及解除锁定需要 Windows 验证。":"当前使用手机验证，进入及解除锁定需要手机代码。";
    }
    [RelayCommand(CanExecute=nameof(CanSavePhone))]
    private void SelectPhoneVerification()=>WindowsHelloEnabled=false;
    private bool CanSelectWindowsHello()=>CanSavePhone()&&WindowsHelloAvailable;
    [RelayCommand(CanExecute=nameof(CanSelectWindowsHello))]
    private void SelectWindowsHello()=>WindowsHelloEnabled=true;
    public async Task CheckHelloAvailabilityAsync()
    {
        WindowsHelloAvailable=vault is not null && await vault.IsWindowsHelloAvailableAsync();
        if(!WindowsHelloAvailable) SecurityMessage="尚未配置 Windows Hello，只能使用手机验证。请先在 Windows 设置中配置 PIN、指纹或人脸。";
    }
    // 凭证仅用于本次开关验证，不进入 DesktopSettings 或日志。
    public string SecurityPassword {get;set;}="";
    public string SecurityCode {get;set;}="";
    public string DocumentPassword {get;set;}="";
    public string DocumentPasswordConfirmation {get;set;}="";
    public event Action? DocumentInputsCleared;

    // 仅在用户编辑时更新提示。保存或锁定时模型先清空，再清理控件，保留操作结果。
    internal void NotifyDocumentDraftChanged()
    {
        DocumentPasswordMessage = DocumentPassword.Length == 0 && DocumentPasswordConfirmation.Length == 0
            ? "未输入新密码，当前设置保持不变。"
            : "新密码尚未保存。";
    }
    [ObservableProperty] private string documentPasswordMessage="文档加密密码统一用于税务底稿、投资绩效归档及解密，在当前加密数据库内保存。旧文件仍需要其原密码，可在此切换。";
    [RelayCommand(CanExecute=nameof(CanSavePhone))]
    private async Task SaveDocumentPasswordAsync()
    {
        if(DocumentPassword.Length is <12 or >1024 || DocumentPassword!=DocumentPasswordConfirmation)
        {DocumentPasswordMessage="请填写 12—1024 个字符，并确保两次密码一致。";return;}
        try {DocumentPasswordMessage=await State.RunAsync(()=>vault!.SetDocumentEncryptionPasswordAsync(DocumentPassword))?"文档加密密码已保存，所有文档导出与解密立即使用此设置。":"文档加密密码未保存，请检查提示后重试。";}
        finally {DocumentPassword="";DocumentPasswordConfirmation="";DocumentInputsCleared?.Invoke();}
    }
    public event Action? SecurityInputsCleared;
    [ObservableProperty] private string message = "桌面日志保存后立即生效；数据库目录下次启动生效，原数据库不会移动。";
    public string[] LogLevels { get; } = ["Debug", "Info", "Warn", "Error"];

    public SettingsViewModel(WorkspaceState state, IDesktopSettingsService service,IVaultService? vault=null,IDataCleanupGateway? cleanup=null,
        IAiModelService? aiModels=null)
    {
        State = state; this.service = service; this.vault=vault;Cleanup=new(cleanup);
        AiModels = new(aiModels);
        workerLogSettingsGateway=cleanup as IWorkerLogSettingsGateway;
        InitializeWebhooks(); Reload(); InitializeNavigation();
        state.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(state.IsBusy)) {SaveCommand.NotifyCanExecuteChanged(); SavePhoneVerificationCommand.NotifyCanExecuteChanged();SaveDocumentPasswordCommand.NotifyCanExecuteChanged();SelectPhoneVerificationCommand.NotifyCanExecuteChanged();SelectWindowsHelloCommand.NotifyCanExecuteChanged();NotifyEmailCommands();} };
    }
    public void Reload()
    {
        // 模型配置独立加载，普通设置读取失败不会将密钥带入设置对象。
        AiModels.Reload();
        var settings = service.Load();
        LoadWorkspace(settings.Workspace);
        DatabaseDirectory = settings.DatabaseDirectory; LogDirectory = settings.LogDirectory;
        LoggingEnabled = settings.LoggingEnabled; LogLevel = settings.LogLevel;
        LogRetentionFiles = settings.LogRetentionFiles; LogFileSizeMb = settings.LogFileSizeMb;
        ApplyWorkerLogSettings(null);
        WorkerLogSettingsMessage = "打开本页时读取后台设置。";
        if(SecuritySettingsAvailable) {savedWindowsHelloEnabled=vault!.UsesWindowsHello; WindowsHelloEnabled=savedWindowsHelloEnabled;}
        OnPropertyChanged(nameof(HasLoginMethodChanges));
        SecurityMessage=WindowsHelloEnabled?"当前使用 Windows Hello，进入及解除锁定需要 Windows 验证。":"当前使用手机验证，进入及解除锁定需要手机代码。";
        OnPropertyChanged(nameof(SecuritySettingsAvailable)); ClearSecurityInputs();
        SelectPhoneVerificationCommand.NotifyCanExecuteChanged();SelectWindowsHelloCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowPhoneCode));
        if(SecuritySettingsAvailable)DocumentPasswordMessage=vault!.DocumentEncryptionPassword.Length>0?"已配置统一文档加密密码。留空保持当前密码；旧文件仍使用其原密码。":"尚未配置文档加密密码，请在此统一设置。";
        Message = "桌面日志保存后立即生效；数据库目录下次启动生效，原数据库不会移动。";
    }
    private bool CanSave() => State.IsIdle&&!DingTalk.Busy&&!WeChat.Busy&&!WorkerLogSettingsBusy;
    private bool CanSavePhone()=>State.IsIdle && SecuritySettingsAvailable;
    private bool ValidateSecurityInputs()
    {
        string? error=string.IsNullOrEmpty(SecurityPassword)?"请输入创建数据库时设置的主密码，以确认修改验证方式。"
            : ShowPhoneCode && (SecurityCode.Length!=6 || !SecurityCode.All(c=>c is >= '0' and <= '9'))
                ?"请输入当前手机上的新六位验证码，以确认切换验证方式。":null;
        if(error is null) return true;
        SecurityMessage=error;Message="验证方式尚未保存。";State.Status=error;return false;
    }
    /// <summary>登录开关保存在加密库，单独验证并即时生效，不与路径／日志设置混为一项。</summary>
    [RelayCommand(CanExecute=nameof(CanSavePhone))]
    private async Task SavePhoneVerificationAsync()=>await SaveVerificationAsync();
    private async Task<bool> SaveVerificationAsync()
    {
        if(!ValidateSecurityInputs()) return false;
        try
        {
            var rebind=vault!.UsesWindowsHello && !WindowsHelloEnabled;
            if(await State.RunAsync(()=>vault.SetLoginMethodAsync(WindowsHelloEnabled,SecurityPassword,SecurityCode)))
            {
                savedWindowsHelloEnabled=WindowsHelloEnabled;
                OnPropertyChanged(nameof(HasLoginMethodChanges));
                SecurityMessage=WindowsHelloEnabled?"已使用 Windows Hello 验证，下次进入或解锁需要 Windows Hello。":"已选择手机验证，下次进入或解锁需要手机代码。";
                OnPropertyChanged(nameof(ShowPhoneCode));
                if(rebind) PhoneEnrollmentRequired?.Invoke();
                return true;
            }
            else
            {
                WindowsHelloEnabled=savedWindowsHelloEnabled;
                SecurityMessage="验证方式未修改："+State.Status;
                return false;
            }
        }
        finally {ClearSecurityInputs();}
    }
    public void ClearSecurityInputs() {ClearDatabasePassword();SecurityPassword=""; SecurityCode=""; DocumentPassword="";DocumentPasswordConfirmation="";SecurityInputsCleared?.Invoke();ClearEmailInput();DingTalk?.ClearInputs();WeChat?.ClearInputs();}
    [RelayCommand]
    private void BrowseDatabase() { var path = State.Interaction.PickFolder(); if (path is not null) DatabaseDirectory = path; }
    [RelayCommand]
    private void BrowseLogs() { var path = State.Interaction.PickFolder(); if (path is not null) LogDirectory = path; }
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if(HasLoginMethodChanges && !ValidateSecurityInputs()) return;
        if(HasWorkerLogChanges&&!await SaveWorkerLogSettingsAsync())return;
        if(HasEmailChanges&&!await SaveEmailCoreAsync())return;
        if(DingTalk.HasChanges&&!await DingTalk.SaveCoreAsync())return;
        if(WeChat.HasChanges&&!await WeChat.SaveCoreAsync())return;
        if(DocumentPassword.Length>0 || DocumentPasswordConfirmation.Length>0)
        {await SaveDocumentPasswordAsync();if(!DocumentPasswordMessage.Contains("已保存"))return;}
        var settings = new DesktopSettings(DatabaseDirectory, LogDirectory, LoggingEnabled, LogLevel, LogRetentionFiles, LogFileSizeMb)
            { Workspace = WorkspaceInput() };
        if (!await State.RunAsync(() => service.SaveDatabaseAsync(settings, DatabasePassword))) return;
        savedWorkspace = service.Load().Workspace;
        ClearDatabasePassword();
        if(HasLoginMethodChanges)
        {
            if(!await SaveVerificationAsync())
            {Message="桌面日志已生效；数据库目录已保存；验证方式未修改，请重新选择并完成验证。";return;}
            Message="设置已保存，验证方式和桌面日志立即生效；数据库目录下次启动生效。";
        }
        else Message="桌面日志已立即生效；数据库目录下次启动生效。当前验证方式保持不变。";
        Message += $" 已保存的工作区选项为 {savedWorkspace.Provider}，重新打开后生效。";
        State.Status=Message;
    }
}
