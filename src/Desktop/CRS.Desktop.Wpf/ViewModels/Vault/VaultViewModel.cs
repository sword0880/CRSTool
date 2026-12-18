using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Application.Abstractions;
using CRS.DesktopClient.Services;

namespace CRS.DesktopClient.ViewModels;

/// <summary>保险库界面只调用应用端口；密码不绑定普通文本控件、不进入设置或日志。</summary>
public partial class VaultViewModel(IVaultService vault,IDesktopSettingsService settings,IUserInteraction interaction) : ObservableObject
{
    [ObservableProperty] private string directory=settings.Load().DatabaseDirectory;
    [ObservableProperty] private string backupPath="";
    [ObservableProperty] private string targetDirectory="";
    [ObservableProperty] private string recoveryKey="";
    [ObservableProperty] private bool recoverySaved;
    [ObservableProperty] private bool useRecovery;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private System.Windows.Media.Imaging.BitmapSource? enrollmentQr;
    [ObservableProperty] private string mfaRecoveryCodes="";
    [ObservableProperty] private bool mfaRecoverySaved;
    [ObservableProperty] private string authenticationHint=vault.IsUnlocked?"当前已解锁，可创建加密备份、改密或更换手机。":"正在读取已保存的身份验证方式……";
    [ObservableProperty] private VaultState directoryState=vault.Inspect(settings.Load().DatabaseDirectory);
    [ObservableProperty] private bool localKeyAvailable=vault.HasLocalKey(settings.Load().DatabaseDirectory);
    [ObservableProperty] private bool useMasterPassword;
    [ObservableProperty] private bool showDirectoryOptions;
    [ObservableProperty] private string status=StateMessage(vault.Inspect(settings.Load().DatabaseDirectory));
    // PasswordBox 将输入交给本会话，完成操作后主动清空，不做持久化。
    public string Password {get;set;}="";
    public string NewPassword {get;set;}="";
    public string Secret {get;set;}="";
    // 提示使用缓存值；后台备份期间界面绑定不再查询持有门闩的数据库。
    [ObservableProperty] private string backupCapacityHint=DescribeCapacity(vault.BackupCapacity);
    private static string DescribeCapacity(VaultBackupCapacity? capacity)
    {
        if (capacity is null) return "解锁后可查看备份容量。";
        var amount=$"当前数据约 {capacity.DatabaseBytes / 1048576d:F1} MiB，备份支持上限 {capacity.MaximumBytes / 1073741824d:F0} GiB。";
        return amount + (capacity.ExceedsLimit ? " 已超出备份上限，请先处理容量；原库不会自动删除。"
            : capacity.NearLimit ? " 已接近上限，请及时备份并规划容量。" : " 备份按块加密，已有备份不会被覆盖。");
    }
    public string Code {get;set;}="";
    public string MfaRecoveryCode {get;set;}="";
    private string? unlockedDirectory=vault.IsUnlocked?settings.Load().DatabaseDirectory:null;
    private AuthenticationState? localVerificationMethod;
    private bool readyAfterRun;
    public bool IsUnlocked=>vault.IsUnlocked;
    public string PageHeading=>"身份验证";
    public string PageDescription=>"使用已设置的手机验证或 Windows Hello 解锁";
    // 相同提示仅显示一次；错误与操作结果仍在验证区下方独立展示。
    public bool ShowStatus=>!string.IsNullOrWhiteSpace(Status) && Status!=AuthenticationHint;
    partial void OnStatusChanged(string value)=>OnPropertyChanged(nameof(ShowStatus));
    partial void OnAuthenticationHintChanged(string value)=>OnPropertyChanged(nameof(ShowStatus));
    public bool ShowMaintenance=>IsNewVault || DirectoryState is VaultState.Invalid or VaultState.PlaintextRejected;
    public bool ShowEnrollmentPanel=>vault.Authentication==AuthenticationState.PendingEnrollment;
    [ObservableProperty] private bool windowsHelloAvailable;
    // 首次选择与已登记 Hello 分开显示，验证码失败时永远不会出现替代入口。
    public bool ShowHelloChoice=>Directory==unlockedDirectory && vault.CanChooseWindowsHello && WindowsHelloAvailable;
    partial void OnWindowsHelloAvailableChanged(bool value) {OnPropertyChanged(nameof(ShowHelloChoice)); ChooseWindowsHelloCommand.NotifyCanExecuteChanged();}
    private bool CanRenewLocalVerification=>localVerificationMethod is not null && IsExistingVault && Directory==unlockedDirectory && LocalKeyAvailable && !UseMasterPassword;
    private AuthenticationState VerificationState
    {
        get
        {
            var state=vault.Authentication;
            return state==AuthenticationState.Locked && CanRenewLocalVerification ? localVerificationMethod!.Value : state;
        }
    }
    public bool ShowHelloVerification=>Directory==unlockedDirectory && VerificationState==AuthenticationState.PendingWindowsHello;
    public bool ShowTotp=>IsNewVault || (Directory==unlockedDirectory && VerificationState!=AuthenticationState.PendingWindowsHello && !vault.UsesWindowsHello);
    private bool CanChooseHello()=>!IsBusy && ShowHelloChoice && (RecoveryKey.Length==0 || RecoverySaved);
    private bool CanVerifyHello()=>!IsBusy && ShowHelloVerification;
    public bool IsIdle=>!IsBusy;
    public bool HasDatabaseRecovery=>RecoveryKey.Length>0;
    public bool HasMfaRecoveryCodes=>MfaRecoveryCodes.Length>0;
    public bool IsNewVault=>DirectoryState==VaultState.Missing;
    public bool IsExistingVault=>DirectoryState==VaultState.Encrypted;
    // 已有保险库的日常登录隐藏路径，仅首次创建、异常目录或主动选择恢复位置时展示。
    public bool ShowDirectoryEntry=>IsNewVault || DirectoryState is VaultState.Invalid or VaultState.PlaintextRejected || ShowDirectoryOptions;
    public bool ShowPasswordEntry=>IsNewVault || (IsExistingVault && !vault.IsUnlocked && (UseMasterPassword || (!LocalKeyAvailable && vault.Authentication==AuthenticationState.Locked)));
    public string PasswordEntryLabel=>IsNewVault?"首次设置主密码（至少 12 个字符，用于保护数据库资料）":"本机凭证不可用：用原主密码重新启用本机登录";
    public string UnlockLabel=>LocalKeyAvailable&&!UseMasterPassword?"重试身份验证":"用主密码启用本机登录";
    public event Action? Ready;
    public event Action? LockRequested;
    public event Action? SessionRestricted;
    public event Action? SensitiveCleared;
    private bool CanOperate()=>!IsBusy;
    private bool CanCreate()=>!IsBusy && IsNewVault && vault.Authentication==AuthenticationState.Locked;
    private bool CanUnlock()=>!IsBusy && IsExistingVault && !vault.IsUnlocked;
    // 控件门槛对应服务端状态，不让未验证密码时的按钮误导用户。
    private bool CanEnroll()=>!IsBusy && Directory==unlockedDirectory && vault.Authentication==AuthenticationState.PendingEnrollment;
    private bool CanVerify()=>!IsBusy && Directory==unlockedDirectory && VerificationState is AuthenticationState.PendingEnrollment or AuthenticationState.PendingMfa;
    private bool CanRecoverPhone()=>!IsBusy && Directory==unlockedDirectory && vault.Authentication==AuthenticationState.PendingMfa;
    private bool CanAuthorized()=>!IsBusy && Directory==unlockedDirectory && vault.IsUnlocked;
    // 手机维护仅属于 TOTP，Hello 会话不展示也不启用不适用的手机操作。
    private bool CanPhoneMaintenance()=>CanAuthorized() && ShowTotp;
    private bool CanContinue()=>!IsBusy && Directory==unlockedDirectory && (RecoveryKey.Length==0 || RecoverySaved)
        && (vault.IsUnlocked || (vault.Authentication==AuthenticationState.AwaitingRecoveryConfirmation && MfaRecoverySaved));
    partial void OnIsBusyChanged(bool value) {OnPropertyChanged(nameof(IsIdle)); Refresh();}
    partial void OnDirectoryChanged(string value) {UpdateDirectoryState(); Status=StateMessage(DirectoryState); Refresh();}
    private void UpdateDirectoryState()
    {
        DirectoryState=vault.Inspect(Directory); LocalKeyAvailable=vault.HasLocalKey(Directory);
        OnPropertyChanged(nameof(IsNewVault)); OnPropertyChanged(nameof(IsExistingVault)); OnPropertyChanged(nameof(ShowPasswordEntry));
        OnPropertyChanged(nameof(ShowMaintenance)); OnPropertyChanged(nameof(ShowEnrollmentPanel));
        OnPropertyChanged(nameof(ShowDirectoryEntry));
        OnPropertyChanged(nameof(PasswordEntryLabel)); OnPropertyChanged(nameof(UnlockLabel));
    }
    private static string StateMessage(VaultState state)=>state switch
    {
        VaultState.PlaintextRejected=>"检测到未加密旧库，本版本拒绝读取和迁移。请另选新的空目录，旧库和附属文件会保持原样。",
        VaultState.Encrypted=>"已有加密保险库，无需重新创建主密码。按已选手机代码或 Windows Hello 验证进入；换电脑或本机凭证丢失时使用主密码或恢复密钥。",
        VaultState.Invalid=>"当前目录格式未知或不完整，不会自动覆盖或重建。请检查资料或选择新的空目录恢复备份。",
        _=>"当前没有保险库，请明确创建新库或从加密备份恢复。主密码至少 12 个字符。"
    };
    partial void OnRecoverySavedChanged(bool value) {ContinueCommand.NotifyCanExecuteChanged(); ChooseWindowsHelloCommand.NotifyCanExecuteChanged();}
    partial void OnUseMasterPasswordChanged(bool value) {OnPropertyChanged(nameof(UnlockLabel)); Refresh();}
    partial void OnShowDirectoryOptionsChanged(bool value)=>OnPropertyChanged(nameof(ShowDirectoryEntry));
    partial void OnMfaRecoverySavedChanged(bool value)=>ContinueCommand.NotifyCanExecuteChanged();
    partial void OnRecoveryKeyChanged(string value)=>OnPropertyChanged(nameof(HasDatabaseRecovery));
    partial void OnMfaRecoveryCodesChanged(string value)=>OnPropertyChanged(nameof(HasMfaRecoveryCodes));
    private void Refresh()
    {
        CreateCommand.NotifyCanExecuteChanged(); UnlockCommand.NotifyCanExecuteChanged(); ChangePasswordCommand.NotifyCanExecuteChanged();
        ResetPasswordCommand.NotifyCanExecuteChanged(); BackupCommand.NotifyCanExecuteChanged(); RestoreCommand.NotifyCanExecuteChanged();
        LockCommand.NotifyCanExecuteChanged(); ContinueCommand.NotifyCanExecuteChanged(); OnPropertyChanged(nameof(IsUnlocked));
        if (!IsBusy) BackupCapacityHint=DescribeCapacity(vault.BackupCapacity);
        OnPropertyChanged(nameof(ShowPasswordEntry));
        BeginEnrollmentCommand.NotifyCanExecuteChanged(); VerifyCodeCommand.NotifyCanExecuteChanged(); RecoverPhoneCommand.NotifyCanExecuteChanged(); ReplacePhoneCommand.NotifyCanExecuteChanged();
        ChooseWindowsHelloCommand.NotifyCanExecuteChanged(); VerifyWindowsHelloCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowHelloChoice)); OnPropertyChanged(nameof(ShowHelloVerification)); OnPropertyChanged(nameof(ShowTotp));
    }
    private async Task Run(Func<Task> action)
    {
        IsBusy=true;
        try { await action(); }
        catch(OperationCanceledException) {readyAfterRun=false; Status="操作已取消；未通过验证时数据保持锁定。";}
        catch(Exception ex) {readyAfterRun=false; Status=ex is CrsException?ex.Message:"安全操作失败，请核对凭证、备份格式和文件权限。原文件未被覆盖。"; interaction.ShowError(Status); }
        finally { Password=""; NewPassword=""; Secret=""; Code=""; MfaRecoveryCode=""; UpdateDirectoryState(); IsBusy=false; }
        // 日常验证码通过即进入，先结束忙碌状态，避免关闭安全窗口时被后台门槛拦截。
        if(readyAfterRun) {readyAfterRun=false; Ready?.Invoke();}
    }
    private async Task SaveLocation(string path)=>await settings.SaveAsync(settings.Load() with {DatabaseDirectory=path});
    [RelayCommand(CanExecute=nameof(CanCreate))]
    private async Task CreateAsync()=>await Run(async()=>
    {
        RecoverySaved=false; var created=await vault.CreateAsync(Directory,Password); RecoveryKey=created.RecoveryKey;
        localVerificationMethod=null;
        unlockedDirectory=Directory;
        Status="请离线保存恢复密钥并勾选确认。主密码与恢复密钥全部丢失后，无法在新电脑恢复数据。";
        await ShowEnrollment();
        WindowsHelloAvailable=await vault.IsWindowsHelloAvailableAsync();
        await SaveLocation(Directory);
        UpdateDirectoryState();
    });
    [RelayCommand(CanExecute=nameof(CanUnlock))]
    private async Task UnlockAsync()=>await Run(async()=>
    {
        ClearMfaDisplay();
        localVerificationMethod=null;
        var useLocalKey=LocalKeyAvailable && !UseMasterPassword;
        if(useLocalKey) await vault.BeginLocalUnlockAsync(Directory);
        else await vault.UnlockAsync(Directory,Password);
        unlockedDirectory=Directory;
        if(vault.IsUnlocked)
        {
            await SaveLocation(unlockedDirectory); Status="手机验证已关闭，已通过本机受保护凭证进入。";
            ClearSensitiveDisplay(); readyAfterRun=true;
        }
        else
        {
            var state=vault.Authentication;
            if(state==AuthenticationState.PendingEnrollment) await ShowEnrollment();
            else
            {
                if(useLocalKey && state is AuthenticationState.PendingMfa or AuthenticationState.PendingWindowsHello)
                    localVerificationMethod=state;
                Status=AuthenticationHint=VerificationHint(state);
            }
        }
    });
    /// <summary>本机自动准备受限手机验证，不自动进入业务界面。</summary>
    public async Task InitializeAsync()
    {
        WindowsHelloAvailable=await vault.IsWindowsHelloAvailableAsync();
        UpdateDirectoryState();
        if(!vault.IsUnlocked && vault.Authentication==AuthenticationState.Locked && LocalKeyAvailable && !UseMasterPassword) await UnlockAsync();
    }
    [RelayCommand(CanExecute=nameof(CanOperate))]
    private async Task ResetPasswordAsync()=>await Run(async()=> {await vault.ResetPasswordAsync(Directory,Secret,NewPassword); localVerificationMethod=null; unlockedDirectory=Directory; ClearMfaDisplay(); if(!vault.UsesWindowsHello) await ShowEnrollment(); Status=vault.UsesWindowsHello?"主密码已重设，请明确验证 Windows Hello 重新启用本机登录。":"主密码已重设，必须绑定新手机并保存新的恢复码。"; AuthenticationHint=Status;});
    [RelayCommand(CanExecute=nameof(CanChooseHello))]
    private async Task ChooseWindowsHelloAsync()=>await Run(async()=>
    {
        await vault.EnrollWindowsHelloAsync(RecoveryKey.Length==0 || RecoverySaved);
        await SaveLocation(unlockedDirectory!); ClearSensitiveDisplay(); Status="Windows Hello 已启用。"; readyAfterRun=true;
    });
    [RelayCommand(CanExecute=nameof(CanVerifyHello))]
    private async Task VerifyWindowsHelloAsync()=>await Run(async()=>
    {
        await RenewLocalVerificationAsync(AuthenticationState.PendingWindowsHello);
        await vault.VerifyWindowsHelloAsync(); await SaveLocation(unlockedDirectory!);
        ClearSensitiveDisplay(); Status="Windows Hello 验证成功。"; readyAfterRun=true;
    });
    [RelayCommand(CanExecute=nameof(CanAuthorized))]
    private async Task ChangePasswordAsync()=>await Run(async()=> {await vault.ChangePasswordAsync(Password,NewPassword,Code); Status="主密码已修改，恢复密钥仍有效；旧备份仍使用备份时的凭证。";});
    [RelayCommand(CanExecute=nameof(CanAuthorized))]
    private async Task BackupAsync()=>await Run(async()=> {await vault.BackupAsync(BackupPath); Status="加密备份已验证并保存，可使用备份时主密码或恢复密钥恢复。";});
    [RelayCommand(CanExecute=nameof(CanOperate))]
    private async Task RestoreAsync()=>await Run(async()=> {await vault.RestoreAsync(BackupPath,TargetDirectory,Secret,UseRecovery,NewPassword); localVerificationMethod=null; Directory=TargetDirectory; await SaveLocation(Directory); Status="备份已恢复，请用新密码及手机验证码解锁。旧备份会恢复当时的手机绑定、恢复码与使用记录；建议重新绑定。";});
    // 绑定素材只在安全窗口展示，验证完成或关闭窗口后主动清理。
    private async Task ShowEnrollment()
    {
        var material=await vault.BeginEnrollmentAsync();
        try
        {
            using var stream=new System.IO.MemoryStream(material.Png); var bitmap=new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit(); bitmap.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bitmap.StreamSource=stream; bitmap.EndInit(); bitmap.Freeze(); EnrollmentQr=bitmap;
            AuthenticationHint="打开 Microsoft Authenticator → 添加账户 → 其他账户 → 扫描二维码，再填写六位验证码。";
        }
        finally {System.Security.Cryptography.CryptographicOperations.ZeroMemory(material.Png);}
    }
    [RelayCommand(CanExecute=nameof(CanEnroll))]
    private async Task BeginEnrollmentAsync()=>await Run(ShowEnrollment);
    [RelayCommand(CanExecute=nameof(CanVerify))]
    private async Task VerifyCodeAsync()=>await Run(async()=>
    {
        if(Directory!=unlockedDirectory) throw new CrsException("目录已改变，请重新验证主密码。");
        if(vault.Authentication==AuthenticationState.PendingEnrollment)
        {
            MfaRecoveryCodes=string.Join(Environment.NewLine,await vault.ConfirmEnrollmentAsync(Code)); EnrollmentQr=null; MfaRecoverySaved=false;
            AuthenticationHint="手机已验证。请离线保存八条一次性恢复码，勾选确认后进入工作区。"; Status=AuthenticationHint;
        }
        else
        {
            await RenewLocalVerificationAsync(AuthenticationState.PendingMfa);
            await vault.VerifyTotpAsync(Code); await SaveLocation(unlockedDirectory!);
            Status="手机验证成功。"; ClearSensitiveDisplay(); readyAfterRun=true;
        }
    });
    [RelayCommand(CanExecute=nameof(CanRecoverPhone))]
    private async Task RecoverPhoneAsync()=>await Run(async()=> {await vault.RecoverMfaAsync(MfaRecoveryCode,Password); localVerificationMethod=null; ClearMfaDisplay(); await ShowEnrollment(); Status="手机恢复码已消费，只能绑定新手机，当前不能访问业务资料。";});
    [RelayCommand(CanExecute=nameof(CanPhoneMaintenance))]
    private async Task ReplacePhoneAsync()=>await Run(async()=> {await vault.BeginPhoneReplacementAsync(Password,Code); localVerificationMethod=null; SessionRestricted?.Invoke(); unlockedDirectory=Directory; ClearMfaDisplay(); await ShowEnrollment(); Status="请扫描新手机；首码验证失败或取消时旧绑定仍可用。";});
    private void ClearMfaDisplay() {EnrollmentQr=null; MfaRecoveryCodes=""; MfaRecoverySaved=false;}
    public void ClearSensitiveDisplay() {ClearMfaDisplay(); RecoveryKey=""; Password=""; Secret=""; NewPassword=""; Code=""; MfaRecoveryCode=""; SensitiveCleared?.Invoke();}
    private static string VerificationHint(AuthenticationState state)=>state==AuthenticationState.PendingWindowsHello
        ? "使用 Windows Hello 验证身份。" : "输入手机验证器中的六位验证码。";

    private async Task RenewLocalVerificationAsync(AuthenticationState expected)
    {
        if(vault.Authentication!=AuthenticationState.Locked || !CanRenewLocalVerification) return;
        // 只在用户提交验证时建立受限会话，等待输入期间不延长数据库密钥的有效期。
        try
        {
            await vault.BeginLocalUnlockAsync(Directory);
            if(vault.Authentication==expected) return;
        }
        catch(Exception error) when(error is not OperationCanceledException)
        {
            // 本机凭证或加密资料可能已经改变。交给原有主密码恢复入口重新确认。
        }
        vault.Lock();
        localVerificationMethod=null;
        unlockedDirectory=null;
        UseMasterPassword=true;
        AuthenticationHint="请用原主密码重新启用本机登录。";
        throw new CrsException("无法恢复原验证方式，请重新输入主密码。");
    }

    /// <summary>受限认证到期时清除旧绑定素材，日常验证保留用户正在使用的验证入口。</summary>
    public void CheckAuthenticationExpiry()
    {
        if(IsBusy || unlockedDirectory is null || vault.IsUnlocked) return;
        if(vault.Authentication!=AuthenticationState.Locked || CanRenewLocalVerification) return;
        localVerificationMethod=null;
        unlockedDirectory=null;
        ClearSensitiveDisplay();
        Status=AuthenticationHint="验证已过期，请重新验证身份。";
        Refresh();
    }
    [RelayCommand(CanExecute=nameof(CanContinue))]
    private async Task ContinueAsync()
    {
        // 位置保存失败时不能进入使用错误配置的工作区；确认成功后再关闭向导。
        IsBusy=true;
        try
        {
            await SaveLocation(unlockedDirectory!);
            if(vault.Authentication==AuthenticationState.AwaitingRecoveryConfirmation) await vault.CompleteEnrollmentAsync(MfaRecoverySaved && (RecoveryKey.Length==0 || RecoverySaved));
            if(!vault.IsUnlocked) throw new CrsException("手机认证未完成。");
            UpdateDirectoryState(); IsBusy=false; ClearSensitiveDisplay(); RecoverySaved=false; Ready?.Invoke();
        }
        catch(Exception ex) {IsBusy=false; Status=ex is CrsException?ex.Message:"无法保存保险库位置，请检查本机设置目录权限。"; interaction.ShowError(Status);}
    }
    [RelayCommand(CanExecute=nameof(CanOperate))]
    private void Lock() {vault.Lock(); localVerificationMethod=null; unlockedDirectory=null; ClearSensitiveDisplay(); Refresh(); LockRequested?.Invoke();}
}
