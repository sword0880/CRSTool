using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using CRS.Plugins.XueqiuWatch.Core;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class AuthorEditor : WatchEditor
{
    private readonly WorkerWatchClient client;
    private readonly CancellationToken lifetime;
    private readonly DataGrid list = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
        CanUserReorderColumns = false, HeadersVisibility = DataGridHeadersVisibility.Column,
        SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
        GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, RowHeight = 38
    };
    private readonly ComboBox scope = new()
    {
        Width = 124, Height = 30, FontSize = 13, Margin = new(0, 0, 10, 0), Padding = new(8, 3, 8, 3)
    };
    private readonly TextBlock empty = new()
    {
        Text = "暂无作者，可手动添加或从 Excel 导入。",
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };
    private readonly TextBlock count = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock status = new() { Margin = new(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button edit;
    private readonly MenuItem remove;
    private readonly MenuItem restore;
    private Author[] allAuthors = [];

    private Author? SelectedAuthor => (list.SelectedItem as AuthorRow)?.Author;

    public AuthorEditor(Window? owner, Author[] authors, WorkerWatchClient client, CancellationToken lifetime)
        : base(owner, "雪球观察名单", 720)
    {
        this.client = client;
        this.lifetime = lifetime;
        SizeToContent = SizeToContent.Manual;
        Height = 510;
        MinWidth = 570;
        MinHeight = 380;

        scope.ItemsSource = new[] { "观察名单", "已移出名单" };
        scope.SelectedIndex = 0;
        AutomationProperties.SetName(scope, "作者名单范围");

        var add = CreateAddMenuButton();
        edit = IconButton(AsyncAction("编辑所选作者", () => EditAuthorAsync(SelectedAuthor)), SymbolRegular.Edit20);
        remove = MenuAction("移出观察名单", SymbolRegular.PersonDelete20, RemoveAuthorAsync);
        restore = MenuAction("恢复作者并继续跟踪", SymbolRegular.PersonAdd20, RestoreAuthorAsync);
        scope.SelectionChanged += (_, _) => ApplyAuthors(SelectedAuthor?.Account);

        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        menu.Items.Add(MenuAction("刷新名单", SymbolRegular.ArrowClockwise20,
            () => WithFeedbackAsync(() => RefreshAsync(SelectedAuthor?.Account), lifetime)));
        menu.Items.Add(new Separator());
        menu.Items.Add(remove);
        menu.Items.Add(restore);
        var more = IconButton(Action("更多操作", () => menu.IsOpen = true), SymbolRegular.MoreHorizontal20);
        more.ContextMenu = menu;
        menu.PlacementTarget = more;
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(add);
        actions.Children.Add(edit);
        actions.Children.Add(more);
        add.Margin = edit.Margin = new(0, 0, 6, 0);
        DockPanel.SetDock(actions, Dock.Right);
        var summary = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        summary.Children.Add(scope);
        summary.Children.Add(count);
        var toolbar = new DockPanel { Margin = new(0, 0, 0, 12) };
        toolbar.Children.Add(actions);
        DockPanel.SetDock(summary, Dock.Left);
        toolbar.Children.Add(summary);

        list.SetResourceReference(StyleProperty, "UiDenseDataGrid");
        list.SetResourceReference(DataGrid.ColumnHeaderStyleProperty, "UiPluginTableHeader");
        list.SetResourceReference(DataGrid.RowStyleProperty, "UiPluginTableRow");
        list.SetResourceReference(DataGrid.CellStyleProperty, "UiPluginTableCell");
        AutomationProperties.SetName(list, "观察名单作者");
        var cellText = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
        cellText.Setters.Add(new Setter(MarginProperty, new Thickness(10, 0, 8, 0)));
        cellText.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        cellText.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        foreach (var (header, property, width) in new (string, string, DataGridLength)[]
        {
            ("作者", nameof(AuthorRow.Name), new(1, DataGridLengthUnitType.Star)),
            ("雪球账号 ID", nameof(AuthorRow.Account), new(146)),
            ("分组", nameof(AuthorRow.Group), new(128)),
            ("跟踪状态", nameof(AuthorRow.TrackingStatus), new(105))
        })
        {
            list.Columns.Add(new DataGridTextColumn
            {
                Header = header, Binding = new Binding(property), Width = width,
                ElementStyle = cellText
            });
        }
        list.SelectionChanged += (_, _) => UpdateSelectionActions();
        list.MouseDoubleClick += async (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(list, source) is DataGridRow { Item: AuthorRow row } &&
                !row.Author.Archived)
            {
                e.Handled = true;
                await EditAuthorAsync(row.Author);
            }
        };
        var table = new Grid();
        table.Children.Add(list);
        table.Children.Add(empty);
        empty.SetResourceReference(StyleProperty, "UiHintText");

        count.SetResourceReference(StyleProperty, "UiHintText");
        status.SetResourceReference(StyleProperty, "UiStatusText");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var close = IconButton(Action("关闭", Close), SymbolRegular.Dismiss20);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new(0, 10, 0, 0);
        var footer = new StackPanel();
        footer.Children.Add(status);
        footer.Children.Add(ErrorText);
        footer.Children.Add(close);
        ErrorText.Margin = new(0);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);

        var layout = new DockPanel { Margin = new(18) };
        layout.Children.Add(toolbar);
        layout.Children.Add(footer);
        layout.Children.Add(table);
        Content = layout;
        SetAuthors(authors, null);
    }

    private void SetAuthors(Author[] authors, string? selection)
    {
        allAuthors = authors;
        ApplyAuthors(selection);
    }

    private void ApplyAuthors(string? selection)
    {
        var archivedView = scope.SelectedIndex == 1;
        var rows = allAuthors.Where(author => author.Archived == archivedView)
            .Select(author => new AuthorRow(author)).ToArray();
        list.ItemsSource = rows;
        list.SelectedItem = rows.FirstOrDefault(row => row.Account == selection);
        if (list.SelectedItem is { } selected) list.ScrollIntoView(selected);
        empty.Text = archivedView ? "暂无已移出作者。" : "暂无作者，可手动添加或从 Excel 导入。";
        empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        count.Text = archivedView ? $"已移出 {rows.Length} 位作者" : $"观察名单共 {rows.Length} 位作者";
        UpdateSelectionActions();
    }

    private void UpdateSelectionActions()
    {
        var author = SelectedAuthor;
        edit.IsEnabled = author is { Archived: false };
        remove.IsEnabled = author is { Archived: false };
        restore.IsEnabled = author is { Archived: true };
    }

    private async Task RefreshAsync(string? selection)
    {
        var data = await client.AskAsync(new("authors"), lifetime);
        SetAuthors(data.Authors ?? [], selection);
    }

    private async Task EditAuthorAsync(Author? author)
    {
        if (author?.Archived == true) return;
        var groups = allAuthors.Where(row => !row.Archived).Select(row => row.Group).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCulture).ToArray();
        var dialog = new AuthorDetailsEditor(this, author, groups, client, lifetime);
        if (dialog.ShowDialog() == true)
            await WithFeedbackAsync(async () =>
            {
                ShowStatus("作者已保存。");
                if (dialog.SavedActive && author?.Active != true)
                    ShowStatus(await client.StartBackfillAsync(dialog.SavedAccount, author is null, lifetime));
                await RefreshAsync(dialog.SavedAccount);
            }, lifetime);
    }

    private Task RemoveAuthorAsync() => WithFeedbackAsync(async () =>
    {
        if (SelectedAuthor is not { Archived: false } author) return;
        await client.SaveAsync(new("author-save", Author: author with { Archived = true, Active = false }), lifetime);
        await RefreshAsync(author.Account);
        ShowStatus("已移出观察名单，历史观点和已采集原帖仍会保留。");
    }, lifetime);

    private Task RestoreAuthorAsync() => WithFeedbackAsync(async () =>
    {
        if (SelectedAuthor is not { Archived: true } author) return;
        await client.SaveAsync(new("author-save", Author: author with { Archived = false, Active = true }), lifetime);
        scope.SelectedIndex = 0;
        await RefreshAsync(author.Account);
        var backfill = await client.StartBackfillAsync(author.Account, false, lifetime);
        ShowStatus(backfill == "作者已保存。" ? "已恢复作者并重新启用跟踪。" : $"已恢复作者。{backfill}");
    }, lifetime);

    private Task ImportAuthorsAsync()
    {
        var picker=new Microsoft.Win32.OpenFileDialog
        {
            Title="导入雪球观察名单",
            Filter="Excel 工作簿 (*.xlsx;*.xls)|*.xlsx;*.xls"
        };
        return picker.ShowDialog(this)==true?ImportWorkbookAsync(picker.FileName):Task.CompletedTask;
    }

    private Task ImportWorkbookAsync(string path) => WithFeedbackAsync(async () =>
    {
        await RefreshAsync(SelectedAuthor?.Account);
        var existing=allAuthors.Select(author=>author.Account).ToHashSet(StringComparer.Ordinal);
        AuthorExcelPreview preview;
        try {preview=await Task.Run(()=>AuthorExcelImport.Read(path,existing,lifetime),lifetime);}
        catch(InvalidDataException error){throw new ArgumentException(error.Message,error);}
        var summary=$"工作表「{preview.Sheet}」\n可导入 {preview.Authors.Length} 位，重复 {preview.Duplicates} 行，无效 {preview.InvalidRows} 行。";
        if(preview.Issues.Length>0)summary+="\n\n"+string.Join("\n",preview.Issues);
        if(preview.Authors.Length==0){MessageBox.Show(this,summary,"导入观察名单");return;}
        var available=WatchProtocol.MaximumAuthors-existing.Count;
        if(preview.Authors.Length>available)
            throw new ArgumentException($"观察名单还可新增 {Math.Max(0,available)} 位作者，本次有 {preview.Authors.Length} 位。请缩减 Excel 后重试。");
        if(MessageBox.Show(this,summary+"\n\n导入后启用跟踪，已有作者保留。是否继续？","导入观察名单",
                MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;

        var saved=0;
        try
        {
            foreach(var author in preview.Authors)
            {
                await client.SaveAsync(new("author-save",Author:author),lifetime);
                saved++;
            }
            scope.SelectedIndex=0;
            await RefreshAsync(preview.Authors[0].Account);
            ShowStatus($"已导入 {saved} 位作者，跳过重复 {preview.Duplicates} 行、无效 {preview.InvalidRows} 行。");
        }
        catch(Exception error) when(!lifetime.IsCancellationRequested &&
            error is ArgumentException or CRS.Worker.Ipc.BackgroundServiceException or IOException)
        {
            ShowStatus($"已确认导入 {saved} 位作者，其余未确认。刷新名单后可重新导入同一文件。");
            await RefreshAsync(null);
            throw;
        }
    },lifetime);

    private void ShowStatus(string? message)
    {
        status.Text = message;
        status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private Button CreateAddMenuButton()
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        menu.Items.Add(MenuAction("手动添加", SymbolRegular.PersonAdd20, () => EditAuthorAsync(null)));
        menu.Items.Add(MenuAction("从 Excel 导入", SymbolRegular.Table20, ImportAuthorsAsync));

        var button = Action("添加作者", () => menu.IsOpen = true);
        button.Height = 36;
        button.Padding = new(10, 0, 8, 0);
        button.SetResourceReference(StyleProperty, "UiPrimaryButton");
        AutomationProperties.SetName(button, "添加作者");
        button.ToolTip = "手动添加或从 Excel 导入";
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new SymbolIcon { Symbol = SymbolRegular.PersonAdd20, FontSize = 18, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = "添加作者", Margin = new(6, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new SymbolIcon { Symbol = SymbolRegular.ChevronDown16, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        button.Content = content;
        button.ContextMenu = menu;
        menu.PlacementTarget = button;
        return button;
    }

    private static Button IconButton(Button button, SymbolRegular symbol)
    {
        var caption = (string)button.Content;
        button.Content = new SymbolIcon { Symbol = symbol, FontSize = 18 };
        button.ToolTip = caption;
        AutomationProperties.SetName(button, caption);
        ToolTipService.SetShowOnDisabled(button, true);
        button.SetResourceReference(StyleProperty, "UiPluginAction");
        button.Width = button.Height = 36;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = new(0);
        button.Margin = new(0);
        return button;
    }

    private static MenuItem MenuAction(string caption, SymbolRegular symbol, Func<Task> handler)
    {
        var item = new MenuItem { Header = caption, Icon = new SymbolIcon { Symbol = symbol, FontSize = 16 } };
        item.Click += async (_, _) => await handler();
        return item;
    }

    private sealed record AuthorRow(Author Author)
    {
        public string Name => Author.Name;
        public string Account => Author.Account;
        public string Group => Author.Group ?? "未分组";
        public string TrackingStatus => Author.Archived ? "已移出" : Author.Active ? "跟踪中" : "已暂停";
    }
}
