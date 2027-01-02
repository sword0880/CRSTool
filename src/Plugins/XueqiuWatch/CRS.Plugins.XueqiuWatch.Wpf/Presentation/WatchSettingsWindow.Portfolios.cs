using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Wpf;
using Microsoft.Win32;

namespace CRS.Xueqiu.Settings;

internal partial class WatchSettingsWindow
{
    private PortfolioHeader[] managed = [];
    private PortfolioImportRow[] pendingImport = [];
    private int importAdded, importExisting;
    internal bool PortfoliosChanged { get; private set; }
    internal string? LocateSymbol { get; private set; }
    private bool ArchivedScope => ManageScope.SelectedIndex == 1;

    private async Task LoadManagedPortfoliosAsync()
    {
        // 查询失败或其他窗口切换了登录账号时，不能留下旧名单供继续操作。
        var selection = ManageList.SelectedItems.OfType<PortfolioHeader>().Select(row=>row.Symbol).ToHashSet();
        var scrollPosition = Scroller(ManageList)?.VerticalOffset;
        managed = [];
        ManageList.ItemsSource = null;
        ManageCount.Text = "正在读取组合清单…";
        var rows = new Dictionary<string, PortfolioHeader>(StringComparer.Ordinal);
        foreach (var filter in new[] { "全部", "归档" })
        {
            for (int offset = 0; ; offset += 30)
            {
                var page = await client.PortfoliosAsync(new("", Offset: offset, Filter: filter), lifetime);
                foreach (var header in page.Items) rows[header.Symbol] = header;
                if (page.Items.Length == 0 || offset + page.Items.Length >= page.Total) break;
            }
        }
        lifetime.ThrowIfCancellationRequested();
        managed = rows.Values.ToArray();
        FilterManaged();
        foreach (var row in ManageList.Items.OfType<PortfolioHeader>().Where(h=>selection.Contains(h.Symbol)))
            ManageList.SelectedItems.Add(row);
        if (scrollPosition.HasValue && ManageList.SelectedItems.Count>0) Scroller(ManageList)?.ScrollToVerticalOffset(scrollPosition.Value);
    }

    private void FilterManaged()
    {
        var selected = ManageList.SelectedItems.OfType<PortfolioHeader>().Select(x=>x.Symbol).ToHashSet();
        var offset = Scroller(ManageList)?.VerticalOffset;
        var query = ManageSearch.Text.Trim();
        var archived = ArchivedScope;
        var result = managed.Where(h => (h.State == "已归档") == archived)
            .Where(h => $"{h.Symbol} {h.Name} {h.Manager} {h.Group ?? ""} {h.State}"
            .Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        ManageList.ItemsSource = result;
        foreach (var item in result.Where(x=>selected.Contains(x.Symbol))) ManageList.SelectedItems.Add(item);
        if (offset.HasValue && selected.Count>0) Scroller(ManageList)?.ScrollToVerticalOffset(offset.Value);
        UpdateSelectionSummary();
        ArchiveSelected.Visibility = ConfirmSelected.Visibility = Visible(!archived);
        RestoreArchived.Visibility = DeleteArchived.Visibility = Visible(archived);
        ManageHint.Text = archived ? "选择一个已归档组合可恢复跟踪或永久删除。永久删除会清除本地历史。"
            : "双击或按 Enter 编辑。Ctrl / Shift 多选。仅就绪预览可确认跟踪。";
        var target = locateOnce;
        locateOnce = null;
        if (target != null && result.FirstOrDefault(h => h.Symbol == target) is { } row)
        {
            ManageList.SelectedItem = row;
            ManageList.ScrollIntoView(row);
        }
    }

    private void ChangeManagedScope(object sender, SelectionChangedEventArgs e)
    {
        if (ManageList != null) FilterManaged();
    }

    private void SearchManagedPortfolios(object sender, TextChangedEventArgs e)
    {
        if (ManageList != null) FilterManaged();
    }

    private async void RefreshManagedPortfolios(object sender, RoutedEventArgs e) =>
        await RunSettingsAsync(LoadManagedPortfoliosAsync);

    private string? locateOnce;
    private string[] Groups => managed.Select(x => x.Group).OfType<string>().Where(x => x.Length > 0)
        .Distinct().OrderBy(x => x).ToArray();

    private async void CreatePortfolio(object sender, RoutedEventArgs e)
    {
        var draft = new PortfolioSettingsEditor(this, "添加组合预览", Groups, adding:true, action:"添加预览");
        if (busy || draft.ShowDialog() != true) return;
        await RunSettingsAsync(async () =>
        {
            var symbol = draft.Symbol;
            var reply = await client.PortfoliosAsync(new(symbol, "preview", Group:draft.TargetGroup), lifetime);
            var header = reply.Items.Single(h=>h.Symbol==symbol);
            PortfoliosChanged |= reply.Created;
            locateOnce = symbol;
            MergeManaged(header);
            Feedback.Text = !reply.Created ? $"{symbol} 已存在（{header.State}），已保留原有设置。" :
                reply.RestrictedUntil != null ? "来源受限，预览已排队。稍后刷新查看，不会自动跟踪。" :
                $"{symbol} · {header.State}。请刷新后核对名称和主理人，再确认跟踪。";
            if (reply.Created && reply.RestrictedUntil == null) await client.RequestPortfolioSyncAsync(lifetime);
        });
    }

    private void SavePortfolioTemplate(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { Filter = "Excel 工作簿 (*.xlsx)|*.xlsx", FileName = "雪球组合导入模板.xlsx" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            using var buffer = new MemoryStream();
            PortfolioExcelImport.Template(buffer);
            File.WriteAllBytes(picker.FileName, buffer.ToArray());
            Feedback.Text = "已保存模板。请在首张工作表填写组合。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Feedback.Text = "模板未保存，请检查文件是否被占用。"; }
    }

    private async void ImportPortfolio(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "Excel 工作簿 (*.xlsx;*.xls)|*.xlsx;*.xls", Title = "导入雪球组合" };
        if (picker.ShowDialog(this) != true) return;
        await RunSettingsAsync(async () =>
        {
            ResetPortfolioImport();
            await LoadManagedPortfoliosAsync();
            var known = managed.Select(x => x.Symbol).ToHashSet(StringComparer.Ordinal);
            var draft = new PortfolioSettingsEditor(this, "Excel 默认分组（表内分组优先）", Groups, action:"读取预览");
            if (draft.ShowDialog() != true) return;
            var group = draft.TargetGroup;
            var file = picker.FileName;
            try { pendingImport = await Task.Run(() => PortfolioExcelImport.Read(file, known, group, lifetime), lifetime); }
            catch (Exception ex) when (ex is not (OperationCanceledException or ArgumentException or OutOfMemoryException))
            { throw new ArgumentException("工作簿无法读取，请使用未加密的 Excel 模板。"); }
            var valid = pendingImport.Count(x => x.Allowed);
            var duplicate = pendingImport.Count(x => x.Result is "已存在" or "表内重复");
            ImportSummary.Text = $"可添加 {valid}   ·   重复或已有 {duplicate}   ·   无效 {pendingImport.Length - valid - duplicate}";
            ImportPreview.ItemsSource = pendingImport;
            ManageBody.Visibility = Visibility.Collapsed;
            ImportPanel.Visibility = Visibility.Visible;
            ImportPreview.Focus();
            Feedback.Text = "仅导入勾选的有效行。预览由后台分批读取，不会自动开启跟踪。";
        });
    }

    private void ResetPortfolioImport()
    {
        pendingImport = [];
        importAdded = importExisting = 0;
        ImportPreview.ItemsSource = null;
        ImportPanel.Visibility = Visibility.Collapsed;
        ManageBody.Visibility = Visibility.Visible;
    }

    private void CancelImport(object sender, RoutedEventArgs e)
    {
        ResetPortfolioImport();
        Feedback.Text = "";
    }

    private async void CommitImport(object sender, RoutedEventArgs e) => await RunSettingsAsync(async () =>
    {
        var rows = pendingImport.Where(x => x.Allowed && x.Selected).ToArray();
        if (rows.Length == 0) throw new ArgumentException("请先勾选需要添加的组合。");
        LocateSymbol = null;
        var processed = 0;
        var restricted = false;
        try
        {
            foreach (var row in rows)
            {
                Feedback.Text = $"已处理 {processed} / {rows.Length} 个组合。";
                var reply = await client.PortfoliosAsync(new(row.Symbol, "preview", Group: row.Group), lifetime);
                var header = reply.Items.Single(h => h.Symbol == row.Symbol);
                // 按回执更新，断线后只重试尚未确认的行。
                var index = Array.IndexOf(pendingImport, row);
                pendingImport[index] = row with { Selected = false, Result = reply.Created ? "已添加预览" : "已存在" };
                processed++;
                // 累计同一预览中已收到的回执。最后一次响应反映当前账号的同步限制。
                if (reply.Created) { importAdded++; PortfoliosChanged = true; }
                else importExisting++;
                restricted = reply.RestrictedUntil != null;
                MergeManaged(header, refresh:false);
            }
        }
        finally
        {
            FilterManaged();
            ImportPreview.Items.Refresh();
            ImportSummary.Text = $"本次已处理 {processed} 行 · 未确认 {rows.Length-processed} 行，重试仅提交勾选的有效行";
        }
        var summary = $"已添加 {importAdded} 个预览，跳过 {importExisting} 个已有组合。";
        var canSync = importAdded > 0 && !restricted;
        ResetPortfolioImport();
        if (canSync)
        {
            try { await client.RequestPortfolioSyncAsync(lifetime); }
            catch (IOException error) when (error is not WatchAccessException { Code: "Forbidden" })
            {
                // 预览已有回执。同步回包可能丢失，不能自动重发或提示重新导入。
                Feedback.Text = summary + "即时同步未确认，请稍后刷新组合清单。";
                return;
            }
        }
        Feedback.Text = summary + (restricted ? "当前同步受限，请稍后刷新。" : "后台分批核对，请稍后刷新。");
    });

    private void UpdateSelectionSummary()
    {
        var count = ManageList.SelectedItems.Count;
        var ready = ManageList.SelectedItems.OfType<PortfolioHeader>().Count(h => h.State == "预览");
        ManageCount.Text = $"共 {ManageList.Items.Count} 个" +
            (count == 0 ? "" : $" · 已选 {count}" + (ready == 0 ? "" : $" · 可跟踪 {ready}"));
        ConfirmSelected.IsEnabled = !ArchivedScope && ready > 0;
    }

    private void OnManagedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        EditSelected.IsEnabled = ManageList.SelectedItems.Count == 1;
        EditSelected.Content = ArchivedScope ? "查看" : "编辑";
        MoveSelected.IsEnabled = !ArchivedScope && ManageList.SelectedItems.Count != 0;
        UpdateSelectionSummary();
        var single = ManageList.SelectedItems.Count == 1 ? ManageList.SelectedItem as PortfolioHeader : null;
        ArchiveSelected.IsEnabled = single?.State is "跟踪中" or "已暂停";
        RestoreArchived.IsEnabled = DeleteArchived.IsEnabled = single?.State == "已归档";
    }

    private async void ChangeArchive(object sender, RoutedEventArgs e) => await RunSettingsAsync(async () =>
    {
        if (ManageList.SelectedItems.Count != 1 || ManageList.SelectedItem is not PortfolioHeader row) return;
        var (action, title, question) = sender switch
        {
            _ when sender == ArchiveSelected && row.State is "跟踪中" or "已暂停" =>
                ("archive", "归档组合", "归档后停止同步，保留本地历史。确定归档吗？"),
            _ when sender == RestoreArchived && row.State == "已归档" =>
                ("follow", "恢复跟踪", "恢复后将重新开始定期同步。确定恢复吗？"),
            _ when sender == DeleteArchived && row.State == "已归档" =>
                ("delete", "永久删除", "将永久删除此组合及其全部本地历史，无法撤销。确定删除吗？"),
            _ => throw new ArgumentException("请重新选择组合。")
        };
        if (MessageBox.Show(this, $"{row.Name}（{row.Symbol}）\n{question}", title, MessageBoxButton.YesNo,
            action == "delete" ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await client.PortfoliosAsync(new(row.Symbol, action, row.Revision), lifetime);
        PortfoliosChanged = true;
        LocateSymbol = action == "follow" ? row.Symbol : null;

        await LoadManagedPortfoliosAsync();
        if (action == "follow") await client.RequestPortfolioSyncAsync(lifetime);
        Feedback.Text = $"{row.Symbol} 已{title}。";
    });

    private async void MoveManagedPortfolios(object sender, RoutedEventArgs e) => await RunSettingsAsync(async () =>
    {
        var rows = ManageList.SelectedItems.Cast<PortfolioHeader>().Where(row=>row.State!="已归档").ToArray();
        if (rows.Length == 0) throw new ArgumentException("请选择需要调整分组的组合。");
        var draft = new PortfolioSettingsEditor(this, $"调整 {rows.Length} 个组合的分组", Groups, action:"下一步");
        if (draft.ShowDialog() != true) return;
        var group = draft.TargetGroup;
        var name = group.Length == 0 ? "未分组" : group;
        if (MessageBox.Show(this, $"将所选 {rows.Length} 个组合移至「{name}」？", "调整分组",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            foreach (var h in rows.Where(h=>(h.Group ?? "")!=group))
                await SaveLocalAsync(h,"group",group,refresh:false);
        }
        finally { FilterManaged(); }
        Feedback.Text = $"已将 {rows.Length} 个组合移至「{name}」。";
    });

    private async void ConfirmManagedPortfolios(object sender, RoutedEventArgs e) => await RunSettingsAsync(async () =>
    {
        var ready = ManageList.SelectedItems.Cast<PortfolioHeader>().Where(h => h.State == "预览").ToArray();
        if (ready.Length == 0) throw new ArgumentException("请选择已读取并核对过主理人的预览。");
        if (MessageBox.Show(this, $"是否对所选的 {ready.Length} 个就绪预览开启长期跟踪？其余状态的组合不变。",
            "确认跟踪", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            foreach (var h in ready)
            {
                var reply = await client.PortfoliosAsync(new(h.Symbol, "follow", h.Revision), lifetime);
                var saved = reply.Items.Single(row => row.Symbol == h.Symbol);
                if (saved.State != "跟踪中" || saved.Revision == h.Revision)
                    throw new InvalidOperationException("跟踪状态需刷新核对。");
                MergeManaged(saved, refresh:false);
                PortfoliosChanged = true;
            }
        }
        finally { FilterManaged(); }
        await client.RequestPortfolioSyncAsync(lifetime);
        Feedback.Text = $"已开启 {ready.Length} 个组合的长期跟踪。";
    });
}
