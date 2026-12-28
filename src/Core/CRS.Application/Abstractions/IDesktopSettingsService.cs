namespace CRS.Application.Abstractions;

/// <summary>保存本机日志与数据库设置；前台不直接读写设置文件。</summary>
public interface IDesktopSettingsService
{
    DesktopSettings Load();
    Task SaveAsync(DesktopSettings settings);
    Task TestDatabaseAsync(WorkspaceDatabase database, string password, CancellationToken token) =>
        throw new NotSupportedException();
    Task SaveDatabaseAsync(DesktopSettings settings, string password) => SaveAsync(settings);
    IEncryptedVaultArchive? OpenArchive() => null;
    int? LoadOverviewTaxYear() => null;
    void SaveOverviewTaxYear(int year) { }
}

public sealed record DesktopSettings(string DatabaseDirectory, string LogDirectory,
    bool LoggingEnabled = true, string LogLevel = "Info", int LogRetentionFiles = 14, int LogFileSizeMb = 1)
{
    public WorkspaceDatabase Workspace { get; init; } = new();
}

/// <summary>本机连接资料。凭据由基础设施按 Windows 用户及目标单独保护。</summary>
public sealed record WorkspaceDatabase(string Provider = "SQLite", string Host = "127.0.0.1",
    int Port = 5432, string Database = "", string Username = "", string ProtectedCredential = "")
{
    public override string ToString() => Provider;
}

/// <summary>宿主绑定插件标识。调用方只接触本插件的键和值。</summary>
public interface IWorkspacePreferences
{
    Task<string?> ReadAsync(string key, CancellationToken token);
    Task WriteAsync(string key, string value, CancellationToken token);
}

/// <summary>仅在用户明确选择时创建加密归档。提取后仍走原有主密码、恢复密钥和完整性验证。</summary>
public interface IEncryptedVaultArchive
{
    Task<Guid> CreateAsync(IVaultService vault, CancellationToken token);
    Task ExtractAsync(Guid id, string newFile, CancellationToken token);
}
