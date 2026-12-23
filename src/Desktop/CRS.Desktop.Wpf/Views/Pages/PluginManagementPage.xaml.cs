using System.Windows.Controls;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.PluginHost;
using CRS.DesktopClient.Services;
using Wpf.Ui.Controls;

namespace CRS.DesktopClient.Views.Pages;

/// <summary>插件状态图表与操作只投影宿主快照，启停配置仍交由宿主保存。</summary>
public partial class PluginManagementPage : UserControl, INotifyPropertyChanged
{
    public IReadOnlyList<PluginManagementRow> Rows { get; }
    public int Running => Rows.Count(row => row.State == PluginState.Started);
    public int Disabled => Rows.Count(row => row.State == PluginState.Disabled);
    public int Failed => Rows.Count(row => row.State == PluginState.Failed);
    public event PropertyChangedEventHandler? PropertyChanged;
    public int ChartMaximum => Math.Max(1, Rows.Count);
    public string TotalLabel => $"共 {Rows.Count} 个插件";
    public string RunningLabel => $"运行中 {Running} / {Rows.Count}";

    private readonly Func<string, Task<string>>? updatePlugin;
    private readonly Func<string, string?>? updateAction;
    private bool updateRunning;
    private readonly Func<string, string?>? readUpdateNotice;
    private readonly System.Windows.Threading.DispatcherTimer updateStatusTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private Func<Task<IReadOnlyList<PluginCatalogRow>>>? readCatalog;
    private Func<PluginCatalogRow,Task<(string Notice, PluginCatalogRow Row)>>? installCatalogPlugin;
    private bool catalogLoaded;
    private bool catalogBusy;

    public PluginManagementPage(IEnumerable<PluginStatus> statuses, Action<string, bool> save, Func<string, bool> nextEnabled,
        Func<string, Task<string>>? updatePlugin=null, Func<string, string?>? updateAction=null, Func<string, string?>? readUpdateNotice=null)
    {
        var snapshot = statuses.ToArray();
        Rows = snapshot.Select(status => new PluginManagementRow(status, save, nextEnabled(status.Id))).ToArray();
        this.updatePlugin=updatePlugin;
        this.updateAction=updateAction;
        this.readUpdateNotice=readUpdateNotice;
        InitializeComponent(); DataContext = this;
        if (readUpdateNotice is not null || updatePlugin is not null)
        {
            updateStatusTimer.Tick += (_, _) => RefreshAutomaticUpdateStatus();
            Loaded += (_, _) =>
            {
                // Apply selection after the child tab/grid has completed its Loaded work.
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!IsLoaded) return;
                    // Keep an existing user selection when the page is reattached.
                    if (PluginTable.SelectedItem is null)
                        PluginTable.SelectedItem = Rows.FirstOrDefault(row => updateAction?.Invoke(row.Id) is not null)
                            ?? Rows.FirstOrDefault();
                    RefreshAutomaticUpdateStatus();
                    updateStatusTimer.Start();
                }));
            };
            Unloaded += (_, _) => updateStatusTimer.Stop();
        }
    }

    internal void SetCatalog(Func<Task<IReadOnlyList<PluginCatalogRow>>> read, Func<PluginCatalogRow,Task<(string Notice, PluginCatalogRow Row)>> install)
    {
        readCatalog=read;
        installCatalogPlugin=install;
        if(Rows.Count==0) PluginTabs.SelectedItem=GitHubTab;
    }

    private async void OnPluginTabChanged(object sender,SelectionChangedEventArgs e)
    {
        if(ReferenceEquals(e.Source,PluginTabs) && ReferenceEquals(PluginTabs.SelectedItem,GitHubTab) && !catalogLoaded)
            await LoadCatalogAsync();
    }

    private async void OnRefreshCatalog(object sender,System.Windows.RoutedEventArgs e) => await LoadCatalogAsync();

    private async Task LoadCatalogAsync()
    {
        if(readCatalog is null || catalogBusy)return;
        SetCatalogBusy(true);
        CatalogNotice.Text="正在读取 GitHub 插件列表…";
        try { await RefreshCatalogAsync(); }
        catch(Exception error) { CatalogNotice.Text=DesktopUpdateService.DescribeFailure(error); }
        finally { SetCatalogBusy(false); }
    }

    private async Task RefreshCatalogAsync()
    {
        var entries=await readCatalog!();
        CatalogEntries.ItemsSource=entries;
        catalogLoaded=true;
        CatalogNotice.Text=entries.Count==0?"GitHub 当前没有发布官方插件。":"已启用的桌面插件会自动检查更新，支持热加载的版本将在空闲时应用。";
    }

    private async void OnInstallCatalogPlugin(object sender,System.Windows.RoutedEventArgs e)
    {
        if(installCatalogPlugin is null || catalogBusy || sender is not System.Windows.Controls.Button { Tag: PluginCatalogRow row })return;
        SetCatalogBusy(true);
        CatalogNotice.Text="正在处理插件…";
        try
        {
            var (notice, updated)=await installCatalogPlugin(row);
            if(CatalogEntries.ItemsSource is IReadOnlyList<PluginCatalogRow> entries)
                CatalogEntries.ItemsSource=entries.Select(entry=>ReferenceEquals(entry,row)?updated:entry).ToArray();
            CatalogNotice.Text=notice;
        }
        catch(Exception error) { CatalogNotice.Text=DesktopUpdateService.DescribeFailure(error); }
        finally { SetCatalogBusy(false); }
    }

    private void SetCatalogBusy(bool value)
    {
        catalogBusy=value;
        RefreshCatalogButton.IsEnabled=!value;
        CatalogEntries.IsEnabled=!value;
    }

    private void OnPluginSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updateRunning) return;
        UpdatePluginAction();
        var selected = PluginTable.SelectedItem as PluginManagementRow;
        PluginUpdateNotice.Text=selected is null ? null : readUpdateNotice?.Invoke(selected.Id) ?? selected.RecoveryMessage;
    }

    private void RefreshAutomaticUpdateStatus()
    {
        if (updateRunning) return;
        var changed = false;
        foreach (var item in Rows) changed |= item.RefreshRuntimeStatus();
        if (changed)
            foreach (var property in new[] { nameof(Running), nameof(Disabled), nameof(Failed), nameof(RunningLabel) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        UpdatePluginAction();
        if (PluginTable.SelectedItem is PluginManagementRow row)
            PluginUpdateNotice.Text = readUpdateNotice?.Invoke(row.Id) ?? row.RecoveryMessage;
        else PluginUpdateNotice.Text = null;
    }

    private void UpdatePluginAction()
    {
        var label=PluginTable.SelectedItem is PluginManagementRow row ? updateAction?.Invoke(row.Id) : null;
        PluginUpdateButton.Content=label;
        PluginUpdateButton.Visibility=label is null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    }

    private async void OnUpdatePlugin(object sender, System.Windows.RoutedEventArgs e)
    {
        if (updatePlugin is null || updateRunning || PluginTable.SelectedItem is not PluginManagementRow row) return;
        updateRunning=true;
        PluginUpdateButton.IsEnabled=false;
        PluginUpdateNotice.Text="正在处理插件更新…";
        try {PluginUpdateNotice.Text=await updatePlugin(row.Id);}
        finally
        {
            updateRunning=false;
            RefreshAutomaticUpdateStatus();
            PluginUpdateButton.IsEnabled=true;
        }
    }
}

internal sealed record PluginCatalogRow(DesktopPluginListing Listing,string State,string Action,bool CanAct,bool Restart=false)
{
    public string Title=>$"{Listing.Channel.Name} {Listing.Release.Version.ToString(3)}";
    public string Requirements=>$"Desktop {Listing.DesktopVersion.ToString(3)} · Worker {Listing.MinimumWorkerVersion.ToString(3)} 或更高";
}

/// <summary>当前运行状态和下次启动设置分开显示，保存失败不伪装成操作成功。</summary>
public sealed class PluginManagementRow : ObservableObject
{
    private readonly PluginStatus status;
    private readonly Action<string, bool> save;
    private bool nextEnabled;
    private string? failure;
    private (string? Version, PluginState State, string? Error, string? Recovery) lastStatus;
    internal PluginState State => status.State;
    public string Id => status.Id;
    public string Name => status.Name;
    public string? RecoveryMessage => status.RecoveryMessage;
    public string Version => status.Version ?? "未确定";
    public string StateLabel => status.State switch
    {
        PluginState.Started => "运行中", PluginState.Disabled => "已禁用", PluginState.Failed => "异常",
        PluginState.Discovered => "已发现", PluginState.Verified => "已验证", PluginState.Loaded => "已加载",
        PluginState.Stopping => "停止中", _ => "已停止"
    };
    // 业务层仅公开状态语义；颜色由共享 WPF 资源映射，不再保留多份 HEX 颜色。
    public string StateTone => status.State switch
    {
        PluginState.Started => "Success", PluginState.Failed => "Warning", _ => "Info"
    };
    public string NextLabel => failure ?? (nextEnabled == (status.State != PluginState.Disabled) ? nextEnabled ? "启用" : "禁用" : nextEnabled ? "待启用 · 重启后生效" : "待禁用 · 重启后生效");
    public string Detail => string.Join("\n", new[] { failure, status.Error, status.RecoveryMessage }.Where(text => !string.IsNullOrWhiteSpace(text)));
    public string ActionLabel => nextEnabled ? "下次启动禁用" : "下次启动启用";
    public SymbolRegular ActionIcon => nextEnabled ? SymbolRegular.Pause24 : SymbolRegular.Play24;
    public bool IsNextEnabled => nextEnabled;
    public IRelayCommand ToggleCommand { get; }

    public PluginManagementRow(PluginStatus status, Action<string, bool> save, bool nextEnabled)
    {
        this.status = status; this.save = save; this.nextEnabled = nextEnabled;
        lastStatus = (status.Version, status.State, status.Error, status.RecoveryMessage);
        ToggleCommand = new RelayCommand(Toggle);
    }

    internal bool RefreshRuntimeStatus()
    {
        var current = (status.Version, status.State, status.Error, status.RecoveryMessage);
        if (current == lastStatus) return false;
        lastStatus = current;
        foreach (var property in new[] { nameof(Version), nameof(StateLabel), nameof(StateTone), nameof(NextLabel), nameof(Detail), nameof(RecoveryMessage) })
            OnPropertyChanged(property);
        return true;
    }

    private void Toggle()
    {
        try { save(Id, !nextEnabled); nextEnabled = !nextEnabled; failure = null; }
        catch { failure = "保存失败，请重试"; }
        foreach (var property in new[] { nameof(NextLabel), nameof(Detail), nameof(ActionLabel), nameof(ActionIcon), nameof(IsNextEnabled) })
            OnPropertyChanged(property);
    }
}
