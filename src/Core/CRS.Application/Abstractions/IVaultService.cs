namespace CRS.Application.Abstractions;

public enum VaultState { Missing, Encrypted, PlaintextRejected, Invalid }
public sealed record VaultCreationInfo(string RecoveryKey);
/// <summary>逻辑数据库容量含 WAL 页；界面只显示容量，不暴露位置或密钥。</summary>
public sealed record VaultBackupCapacity(long DatabaseBytes, long MaximumBytes)
{
    public bool ExceedsLimit => DatabaseBytes > MaximumBytes;
    public bool NearLimit => DatabaseBytes >= MaximumBytes / 4 * 3;
}
// 认证状态与短暂展示素材通过端口传递，不含数据库密钥或原生连接。
public enum AuthenticationState { Locked, PendingEnrollment, PendingMfa, AwaitingRecoveryConfirmation, Authenticated, PendingWindowsHello }
public sealed record EnrollmentImage(byte[] Png);
/// <summary>安全用例端口不暴露 DEK、SQLCipher 或密码学类型；恢复只写入新的空目录。</summary>
public interface IVaultService : IDisposable
{
    bool IsUnlocked { get; }
    string DocumentEncryptionPassword=>"";
    Task SetDocumentEncryptionPasswordAsync(string password)=>throw new CrsException("当前不支持文档加密密码设置。");
    /// <summary>保险库内保存的 IBKR Flex 访问配置；未解锁或未保存时为 null。令牌只在解锁会话内读取。</summary>
    IbkrFlexCredential? IbkrFlexCredential=>null;
    /// <summary>保存或替换 Flex 配置。token 为空时保留原令牌；clear 删除本机副本。</summary>
    Task SaveIbkrFlexAsync(IbkrFlexEdit edit)=>throw new CrsException("当前不支持保存 IBKR Flex 令牌。");
    Task<AccountPreferences> ReadAccountPreferencesAsync(CancellationToken token) => Task.FromResult(new AccountPreferences());
    Task SaveAccountPreferencesAsync(AccountPreferences settings,CancellationToken token) =>
        throw new CrsException("当前工作区不支持账户估值设置。");
    Task<AccountSnapshot[]> ReadAccountsAsync(CancellationToken token) => Task.FromResult<AccountSnapshot[]>([]);
    Task StoreAccountAsync(string key, AccountSnapshot? snapshot, CancellationToken token) =>
        throw new CrsException("当前工作区不支持投资账户缓存。");
    VaultBackupCapacity? BackupCapacity { get; }
    bool PhoneVerificationEnabled { get; }
    AuthenticationState Authentication { get; }
    // 旧适配器默认只有 TOTP；Hello 必须由可信操作系统端口完成。
    bool UsesWindowsHello => false;
    bool CanChooseWindowsHello => false;
    Task<bool> IsWindowsHelloAvailableAsync() => Task.FromResult(false);
    Task SetLoginMethodAsync(bool useWindowsHello,string password,string code) => throw new CrsException("当前不支持修改验证方式。");
    Task EnrollWindowsHelloAsync(bool recoverySaved) => throw new CrsException("当前不支持 Windows Hello。");
    Task VerifyWindowsHelloAsync() => throw new CrsException("当前不支持 Windows Hello。");
    VaultState Inspect(string directory);
    // 本机受保护凭证只用于准备手机验证，不代表已经通过业务认证。
    bool HasLocalKey(string directory);
    Task BeginLocalUnlockAsync(string directory);
    Task SetPhoneVerificationAsync(bool enabled,string masterPassword,string code);
    Task<VaultCreationInfo> CreateAsync(string directory,string password);
    Task UnlockAsync(string directory,string password);
    Task<EnrollmentImage> BeginEnrollmentAsync();
    Task<IReadOnlyList<string>> ConfirmEnrollmentAsync(string code);
    Task CompleteEnrollmentAsync(bool recoverySaved);
    Task VerifyTotpAsync(string code);
    Task RecoverMfaAsync(string recoveryCode,string masterPassword);
    Task BeginPhoneReplacementAsync(string password,string code);
    Task ResetPasswordAsync(string directory,string recoveryKey,string newPassword);
    Task ChangePasswordAsync(string oldPassword,string newPassword,string code);
    Task BackupAsync(string path,CancellationToken cancellation=default);
    Task RestoreAsync(string backupPath,string targetDirectory,string secret,bool useRecovery,string newPassword,CancellationToken cancellation=default);
    void Lock();
}
