using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Application.Abstractions;

namespace CRS.DesktopClient.ViewModels;

public partial class SettingsViewModel
{
    private WorkspaceDatabase savedWorkspace = new();
    public IReadOnlyList<string> DatabaseProviders { get; } = ["SQLite", "PostgreSQL"];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UsesPostgres))] private string databaseProvider = "SQLite";
    [ObservableProperty] private string databaseHost = "127.0.0.1";
    [ObservableProperty] private string databasePort = "5432";
    [ObservableProperty] private string databaseName = "";
    [ObservableProperty] private string databaseUser = "";
    [ObservableProperty] private string databaseTestMessage = "";
    public bool UsesPostgres => DatabaseProvider == "PostgreSQL";
    internal string DatabasePassword
    {
        get;
        set { field = value; DatabaseTestMessage = ""; }
    } = "";
    partial void OnDatabaseProviderChanged(string value) => DatabaseTestMessage = "";
    partial void OnDatabaseHostChanged(string value) => DatabaseTestMessage = "";
    partial void OnDatabasePortChanged(string value) => DatabaseTestMessage = "";
    partial void OnDatabaseNameChanged(string value) => DatabaseTestMessage = "";
    partial void OnDatabaseUserChanged(string value) => DatabaseTestMessage = "";
    public event Action? DatabasePasswordCleared;

    private void LoadWorkspace(WorkspaceDatabase database)
    {
        savedWorkspace = database;
        DatabaseProvider = database.Provider;
        DatabaseHost = database.Host;
        DatabasePort = database.Port.ToString();
        DatabaseName = database.Database;
        DatabaseUser = database.Username;
        DatabaseTestMessage = "";
    }

    private WorkspaceDatabase WorkspaceInput() => DatabaseProvider == "SQLite" ? new() :
        new(DatabaseProvider, DatabaseHost.Trim(), int.TryParse(DatabasePort, out var port) ? port : 0,
            DatabaseName.Trim(), DatabaseUser.Trim(), savedWorkspace.ProtectedCredential);

    private void ClearDatabasePassword()
    {
        DatabasePassword = "";
        DatabasePasswordCleared?.Invoke();
    }

    [RelayCommand]
    private async Task TestDatabaseAsync(CancellationToken token)
    {
        if (!State.IsIdle) return;
        var database = WorkspaceInput();
        var password = DatabasePassword;
        DatabaseTestMessage = "正在检查连接与事务读写…";
        var success = await State.RunAsync(() => service.TestDatabaseAsync(database, password, token));
        DatabaseTestMessage = !success ? "连接或读写测试失败，请检查配置和权限。" :
            database != WorkspaceInput() || password != DatabasePassword ? "配置已修改，请重新测试。" :
            UsesPostgres ? "本机 PostgreSQL 读写通过，测试事务已回滚。" : "SQLite 内存测试通过，未打开正式库。";
    }
}
