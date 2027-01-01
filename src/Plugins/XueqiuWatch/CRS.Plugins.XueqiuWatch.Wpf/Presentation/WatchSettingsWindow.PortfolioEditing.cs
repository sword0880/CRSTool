using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Wpf;

namespace CRS.Xueqiu.Settings;

internal partial class WatchSettingsWindow
{
    private bool editingPortfolio;

    private void EditManagedRow(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(ManageList, source) is not DataGridRow { Item: PortfolioHeader row }) return;
        e.Handled = true;
        EditOne(row);
    }

    private void ManagedKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ManageList.SelectedItems.Count != 1) return;
        e.Handled = true;
        EditManaged(sender, e);
    }

    private void EditManaged(object sender, RoutedEventArgs e)
    {
        if (ManageList.SelectedItems.Count == 1 && ManageList.SelectedItem is PortfolioHeader row) EditOne(row);
    }

    private async void EditOne(PortfolioHeader row)
    {
        if (busy || editingPortfolio || lifetime.IsCancellationRequested || ImportPanel.IsVisible) return;
        editingPortfolio = true;
        try
        {
            var archived = row.State == "已归档";
            var draft = new PortfolioSettingsEditor(this, archived ? "查看已归档组合" : "编辑本地组合设置", Groups, row);
            if (draft.ShowDialog() != true || archived) return;
            var changeGroup = draft.TargetGroup != (row.Group ?? "");
            var changePin = draft.Pinned != row.Pinned;
            if (!changeGroup && !changePin) return;
            await RunSettingsAsync(async () =>
            {
                // 旧 Worker 分开提交分组和置顶。只使用上一条成功回执的修订号，不重试非幂等的置顶切换。
                var current = row;
                if (changeGroup) current = await SaveLocalAsync(current, "group", draft.TargetGroup);
                if (changePin) await SaveLocalAsync(current, "pin", null);
                Feedback.Text = $"{row.Symbol} 的本地设置已更新，跟踪状态不变。";
            });
        }
        finally { editingPortfolio = false; }
    }

    private async Task<PortfolioHeader> SaveLocalAsync(PortfolioHeader row, string action, string? group, bool refresh=true)
    {
        try
        {
            var reply = await client.PortfoliosAsync(new(row.Symbol, action, row.Revision, Group:group), lifetime);
            var saved = reply.Items.Single();
            if (saved.Symbol != row.Symbol || saved.Revision == row.Revision || saved.State != row.State ||
                (action == "group" ? (saved.Group ?? "") != group : saved.Pinned == row.Pinned))
                throw new InvalidOperationException();
            PortfoliosChanged = true;
            if (refresh) MergeManaged(saved);
            else
            {
                var index = Array.FindIndex(managed, h=>h.Symbol==saved.Symbol);
                if (index >= 0) managed[index]=saved;
            }
            return saved;
        }
        catch (WatchAccessException ex) when (ex.Code=="Forbidden")
        {
            managed = [];
            ManageList.ItemsSource = null;
            ManageCount.Text = "无权读取";
            throw;
        }
        catch (Exception error) when (error is InvalidOperationException or WatchAccessException or System.IO.IOException)
        {
            throw new ArgumentException("本次更改未全部确认。请刷新后核对版本、分组与置顶状态，已确认的更改会保留。",error);
        }
    }

    private static ScrollViewer? Scroller(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (int i=0; i<VisualTreeHelper.GetChildrenCount(node); i++)
            if (Scroller(VisualTreeHelper.GetChild(node,i)) is { } child) return child;
        return null;
    }

    private void MergeManaged(PortfolioHeader saved, bool refresh = true)
    {
        var index = Array.FindIndex(managed, h => h.Symbol == saved.Symbol);
        if (index < 0) managed = [saved, .. managed];
        else managed[index] = saved;
        if (refresh) FilterManaged();
    }
}
