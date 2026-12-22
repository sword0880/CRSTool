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
        SelectionMode = DataGridSelectionMode.Extended, EnableRowVirtualization = true, EnableColumnVirtualization = true, CanUserSortColumns = false, SelectionUnit = DataGridSelectionUnit.FullRow,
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
    private const int PageSize = AuthorListFilter.PageSize;
    private int page;
    private int matchedCount;
    private int scopeCount;
    private bool bindingFilters;
    private readonly TextBox search = new() { Height = 36, MaxLength = 120, MinWidth = 160, FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "搜索作者名称或账号 ID" };
    private readonly ComboBox group = new() { Height = 36, FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center, DisplayMemberPath = nameof(GroupChoice.Label) };
    private readonly ComboBox tracking = new() { Height = 36, FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock pageText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) };
    private readonly Button previous;
    private readonly Button next;
    private readonly MenuItem pause;
    private readonly MenuItem resume;
    private readonly MenuItem regroup;
    private Author[] allAuthors = [];
    private sealed record GroupChoice(string? Key, string Label);
    private Author[] SelectedAuthors => list.SelectedItems.OfType<AuthorRow>().Select(r => r.Author).ToArray();

    private Author? SelectedAuthor => (list.SelectedItem as AuthorRow)?.Author;

    public AuthorEditor(Window? owner, Author[] authors, WorkerWatchClient client, CancellationToken lifetime)
        : base(owner, "雪球观察名单", 900)
    {
        this.client = client;
        this.lifetime = lifetime;
        SizeToContent = SizeToContent.Manual;
        Height = 630;
        MinWidth = 570;
        MinHeight = 380;

        scope.ItemsSource = new[] { "观察名单", "已移出名单" };
        scope.SelectedIndex = 0;
        AutomationProperties.SetName(scope, "作者名单范围");

        var add = CreateAddMenuButton();
        edit = IconButton(AsyncAction("编辑所选作者", () => EditAuthorAsync(SelectedAuthor)), SymbolRegular.Edit20);
        remove = MenuAction("移出观察名单", SymbolRegular.PersonDelete20, RemoveAuthorAsync);
        restore = MenuAction("恢复作者并继续跟踪", SymbolRegular.PersonAdd20, RestoreAuthorAsync);
        pause = MenuAction("暂停所选作者", SymbolRegular.Person24, () => ChangeAuthorsAsync("暂停跟踪", a => a with { Active = false }, a => !a.Archived && a.Active));
        resume = MenuAction("启用所选作者", SymbolRegular.PersonAdd20, () => ChangeAuthorsAsync("启用跟踪", a => a with { Active = true }, a => !a.Archived && !a.Active, true));
        regroup = MenuAction("修改所选作者分组", SymbolRegular.Edit20, RegroupAsync);
        previous = Action("上一页", () => { page--; ApplyAuthors(null); });
        next = Action("下一页", () => { page++; ApplyAuthors(null); });
        scope.SelectionChanged += (_, _) => ResetFilters();
        tracking.ItemsSource = new[] { "全部状态", "跟踪中", "已暂停" };
        tracking.SelectedIndex = 0;
        AutomationProperties.SetName(search, "搜索作者名称或账号 ID");
        AutomationProperties.SetName(group, "筛选作者分组");
        AutomationProperties.SetName(tracking, "筛选跟踪状态");
        search.TextChanged += (_, _) => ResetPage();
        group.SelectionChanged += (_, _) => ResetPage();
        tracking.SelectionChanged += (_, _) => ResetPage();

        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        menu.Items.Add(MenuAction("刷新名单", SymbolRegular.ArrowClockwise20,
            () => WithFeedbackAsync(() => RefreshAsync(SelectedAuthor?.Account), lifetime)));
        menu.Items.Add(new Separator());
        menu.Items.Add(pause);
        menu.Items.Add(resume);
        menu.Items.Add(regroup);
        var priorityMenu = new MenuItem { Header = "修改采集优先级" };
        foreach (var (priority, label) in new[] { (AuthorPriority.High, "重点"), (AuthorPriority.Normal, "普通"), (AuthorPriority.Low, "低活跃") })
            priorityMenu.Items.Add(MenuAction(label, SymbolRegular.Edit20, () => ChangeAuthorsAsync($"设为{label}", a => a with { Priority = priority }, a => !a.Archived)));
        menu.Items.Add(priorityMenu);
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

        var filters = new Grid { Margin = new(0, 0, 0, 12) };
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        filters.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        filters.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void AddFilter(string label, Control field, int column)
        {
            var gap = column == 0 ? 0 : 8;
            var caption = new TextBlock { Text = label, Margin = new(gap, 0, 0, 5) };
            caption.SetResourceReference(StyleProperty, "UiHintText");
            Grid.SetColumn(caption, column);
            filters.Children.Add(caption);
            field.Margin = new(gap, 0, 0, 0);
            Grid.SetColumn(field, column);
            Grid.SetRow(field, 1);
            filters.Children.Add(field);
        }
        AddFilter("作者名称或账号 ID", search, 0);
        AddFilter("作者分组", group, 1);
        AddFilter("跟踪状态", tracking, 2);
        list.SetResourceReference(StyleProperty, "UiDenseDataGrid");
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(list, true);
        list.SetResourceReference(DataGrid.ColumnHeaderStyleProperty, "UiPluginTableHeader");
        list.SetResourceReference(DataGrid.RowStyleProperty, "UiPluginTableRow");
        list.SetResourceReference(DataGrid.CellStyleProperty, "UiPluginTableCell");
        AutomationProperties.SetName(list, "观察名单作者");
        list.ToolTip = "Ctrl/Shift 多选当前页作者，通过更多菜单批量操作";
        var cellText = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
        cellText.Setters.Add(new Setter(MarginProperty, new Thickness(10, 0, 8, 0)));
        cellText.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        cellText.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        foreach (var (header, property, width) in new (string, string, DataGridLength)[]
        {
            ("作者", nameof(AuthorRow.Name), new(1, DataGridLengthUnitType.Star)),
            ("雪球账号 ID", nameof(AuthorRow.Account), new(146)),
            ("分组", nameof(AuthorRow.Group), new(128)),
            ("跟踪状态", nameof(AuthorRow.TrackingStatus), new(105)), ("优先级", nameof(AuthorRow.PriorityLabel), new(80))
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
        var bottom = new DockPanel();
        DockPanel.SetDock(close, Dock.Right);
        bottom.Children.Add(close);
        bottom.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { pageText, previous, next } });
        footer.Children.Add(bottom);
        ErrorText.Margin = new(0);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);

        var layout = new DockPanel { Margin = new(18) };
        layout.Children.Add(toolbar);
        DockPanel.SetDock(filters, Dock.Top);
        layout.Children.Add(filters);
        layout.Children.Add(footer);
        layout.Children.Add(table);
        Content = layout;
        SetAuthors(authors, null);
    }

    private void SetAuthors(Author[] authors, string? selection)
    {
        allAuthors = authors;
        BindGroups();
        ApplyAuthors(selection);
    }

    private void BindGroups()
    {
        bindingFilters = true;
        var key = (group.SelectedItem as GroupChoice)?.Key;
        var choices = new[] { new GroupChoice(null, "全部分组"), new GroupChoice("", "未分组") }
            .Concat(allAuthors.Where(a => a.Archived == (scope.SelectedIndex == 1) && !string.IsNullOrEmpty(a.Group))
                .Select(a => a.Group!).Distinct().Order(StringComparer.CurrentCulture).Select(g => new GroupChoice(g, g))).ToArray();
        group.ItemsSource = choices;
        group.SelectedItem = choices.FirstOrDefault(c => c.Key == key) ?? choices[0];
        bindingFilters = false;
    }

    private void ResetFilters()
    {
        bindingFilters = true;
        tracking.SelectedIndex = 0;
        tracking.IsEnabled = scope.SelectedIndex != 1;
        group.SelectedIndex = 0;
        bindingFilters = false;
        BindGroups();
        ResetPage();
    }

    private void ResetPage()
    {
        if (bindingFilters) return;
        page = 0;
        ApplyAuthors(null);
    }

    private void ApplyAuthors(string? selection)
    {
        var archivedView = scope.SelectedIndex == 1;
        var scoped = allAuthors.Where(a => a.Archived == archivedView).ToArray();
        var key = (group.SelectedItem as GroupChoice)?.Key;
        var active = tracking.SelectedIndex <= 0 ? (bool?)null : tracking.SelectedIndex == 1;
        var rows = AuthorListFilter.Filter(scoped, archivedView, search.Text, key, active).Select(a => new AuthorRow(a)).ToArray();
        var pages = AuthorListFilter.PageCount(rows.Length);
        var index = Array.FindIndex(rows, row => row.Account == selection);
        if (index >= 0) page = index / PageSize;
        page = Math.Clamp(page, 0, pages - 1);
        var visible = AuthorListFilter.Page(rows, page);
        list.ItemsSource = visible;
        list.SelectedItem = visible.FirstOrDefault(row => row.Account == selection);
        if (list.SelectedItem is { } selected) list.ScrollIntoView(selected);
        empty.Text = scoped.Length == 0 ? (archivedView ? "暂无已移出作者。" : "暂无作者，可手动添加或从 Excel 导入。") : "没有匹配的作者。";
        empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        matchedCount = rows.Length;
        scopeCount = scoped.Length;
        pageText.Text = $"第 {page + 1} / {pages} 页，每页 {PageSize} 位";
        previous.IsEnabled = page > 0;
        next.IsEnabled = page + 1 < pages;
        UpdateSelectionActions();
    }

    private void UpdateSelectionActions()
    {
        var selected = SelectedAuthors;
        count.Text = $"匹配 {matchedCount} / {scopeCount} 位 · 已选 {selected.Length} 位";
        edit.IsEnabled = selected.Length == 1 && !selected[0].Archived;
        remove.IsEnabled = selected.Any(a => !a.Archived);
        restore.IsEnabled = selected.Any(a => a.Archived);
        pause.IsEnabled = selected.Any(a => !a.Archived && a.Active);
        resume.IsEnabled = selected.Any(a => !a.Archived && !a.Active);
        regroup.IsEnabled = remove.IsEnabled;
    }
    private async Task RefreshAsync(string? selection)
    {
        var data = await client.ReadDirectoryAsync(false, lifetime);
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

    private Task RemoveAuthorAsync() => ChangeAuthorsAsync("移出观察名单（保留历史观点及原帖）",
        a => a with { Archived = true, Active = false }, a => !a.Archived);

    private Task RestoreAuthorAsync() => ChangeAuthorsAsync("恢复并启用跟踪",
        a => a with { Archived = false, Active = true }, a => a.Archived, true);

    private Task RegroupAsync()
    {
        var dialog = new GroupEditor(this, allAuthors.Select(a => a.Group).OfType<string>().Distinct().ToArray());
        return dialog.ShowDialog() == true
            ? ChangeAuthorsAsync("修改分组", a => a with { Group = dialog.Group }, a => !a.Archived)
            : Task.CompletedTask;
    }

    private Task ChangeAuthorsAsync(string action, Func<Author, Author> change, Func<Author, bool> eligible, bool requestBackfill = false)
        => WithFeedbackAsync(async () =>
    {
        var targets = SelectedAuthors.Where(eligible).ToArray();
        if (targets.Length == 0) return;
        if (MessageBox.Show(this, $"对当前页选中的 {targets.Length} 位作者执行：{action}？", "确认操作",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var saved = 0;
        try
        {
            foreach (var author in targets)
            {
                await client.SaveAsync(new("author-save", Author: change(author)), lifetime);
                saved++;
            }
            ShowStatus($"已完成 {saved} 位作者：{action}。");
        }
        finally
        {
            if (!lifetime.IsCancellationRequested)
            {
                if (saved != targets.Length) ShowStatus($"已确认 {saved}/{targets.Length} 位，其余未确认，请刷新后重试。");
                await RefreshAsync(null);
                if (requestBackfill && saved > 0)
                {
                    // 单次触发共享采集任务，不为每一位作者分别发起采集。
                    await client.RequestAuthorCollectionAsync(lifetime);
                }
            }
        }
    }, lifetime);

    private sealed class GroupEditor : WatchEditor
    {
        private readonly ComboBox input = new() { IsEditable = true };
        internal string Group { get; private set; } = "";
        internal GroupEditor(Window owner, string[] groups) : base(owner, "修改作者分组", 400)
        {
            input.ItemsSource = groups.Order(StringComparer.CurrentCulture).ToArray();
            Field("分组（留空移至未分组）", input);
            Finish(Action("保存", () =>
            {
                try { Group = WatchInput.Text(input.Text, WatchProtocol.AuthorGroupMaxLength); DialogResult = true; }
                catch (ArgumentException error) { ErrorText.Text = error.Message; }
            }), Action("取消", Close));
        }
    }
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
        if(MessageBox.Show(this,summary+"\n\n导入后启用跟踪，已有作者保留。是否继续？","导入观察名单",
                MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;

        var saved=0;
        try
        {
            ShowStatus($"正在导入作者：0 / {preview.Authors.Length}");
            foreach(var author in preview.Authors)
            {
                await client.SaveAsync(new("author-save",Author:author),lifetime);
                saved++;
                if (saved % 25 == 0 || saved == preview.Authors.Length)
                    ShowStatus($"正在导入作者：{saved} / {preview.Authors.Length}");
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
        public string PriorityLabel => Author.Priority switch { AuthorPriority.High => "重点", AuthorPriority.Low => "低活跃", _ => "普通" };
        public string TrackingStatus => Author.Archived ? "已移出" : Author.Active ? "跟踪中" : "已暂停";
    }
}
