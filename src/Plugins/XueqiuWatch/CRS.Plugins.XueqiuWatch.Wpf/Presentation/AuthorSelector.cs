using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

// Search is local and only a committed selection raises a filter change.
public sealed class AuthorSelector : Button
{
    private Author[] options = [];
    private Author? selected;
    public Author[] ItemsSource { get => options; set => options = value; }
    public Author[] Items => options;
    public int SelectedIndex { set => SelectedItem = options.ElementAtOrDefault(value); }
    public Author? SelectedItem
    {
        get => selected;
        set
        {
            var changed = selected?.Account != value?.Account;
            selected = value;
            Content = new TextBlock { Text = (value?.Name ?? "全部作者") + "  ▾", TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip = value?.Name ?? "选择作者";
            if (changed) SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public event EventHandler? SelectionChanged;

    public AuthorSelector()
    {
        Content = "全部作者  ▾";
        Click += (_, _) =>
        {
            var choice = AuthorPicker.Choose(Window.GetWindow(this), options, selected);
            if (choice is not null) SelectedItem = choice;
        };
    }
}

internal sealed class AuthorPicker : WatchEditor
{
    private sealed record GroupChoice(string? Key, string Label);
    private sealed record Row(Author Author, string Label);
    private readonly ListBox list = new() { DisplayMemberPath = nameof(Row.Label) };
    private readonly TextBox search = new() { MinHeight = 32, MaxLength = 120 };
    private readonly ComboBox group = new() { DisplayMemberPath = nameof(GroupChoice.Label), MinHeight = 32, Width = 135 };
    private readonly TextBlock count = new() { VerticalAlignment = VerticalAlignment.Center };
    private Author? choice;

    internal static Author? Choose(Window? owner, Author[] authors, Author? selected, Func<Author, string>? label = null)
    {
        var picker = new AuthorPicker(owner, authors, selected, label);
        return picker.ShowDialog() == true ? picker.choice : null;
    }

    private AuthorPicker(Window? owner, Author[] authors, Author? selected, Func<Author, string>? label)
        : base(owner, "选择作者", 520)
    {
        SizeToContent = SizeToContent.Manual;
        Height = 500;
        MinHeight = 300;
        MinWidth = 360;
        var options = authors.Select(a => new Row(a, label?.Invoke(a) ?? (a.Account.Length == 0 ? a.Name : $"{a.Name}  ·  {a.Account}"))).ToArray();
        group.ItemsSource = new[] { new GroupChoice(null, "全部分组"), new GroupChoice("", "未分组") }
            .Concat(authors.Where(a => a.Account.Length > 0 && !string.IsNullOrEmpty(a.Group)).Select(a => a.Group!)
                .Distinct().Order(StringComparer.CurrentCulture).Select(g => new GroupChoice(g, g))).ToArray();
        group.SelectedIndex = 0;
        AutomationProperties.SetName(search, "搜索作者名称或账号 ID");
        AutomationProperties.SetName(group, "作者分组");
        AutomationProperties.SetName(list, "匹配作者");
        search.ToolTip = "搜索作者名称或账号 ID";
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(list, true);
        var toolbar = new DockPanel { Margin = new(0, 0, 0, 8) };
        DockPanel.SetDock(group, Dock.Right);
        group.Margin = new(8, 0, 0, 0);
        toolbar.Children.Add(group);
        toolbar.Children.Add(new StackPanel { Children = { new TextBlock { Text = "作者名称或账号 ID" }, search } });
        var footer = new DockPanel { Margin = new(0, 8, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var accept = Action("选择", Commit);
        buttons.Children.Add(accept);
        buttons.Children.Add(Action("取消", Close));
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(count);
        var layout = new DockPanel { Margin = new(18) };
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(toolbar);
        layout.Children.Add(footer);
        layout.Children.Add(list);
        Content = layout;
        void Refresh()
        {
            var account = (list.SelectedItem as Row)?.Author.Account ?? selected?.Account;
            var key = (group.SelectedItem as GroupChoice)?.Key;
            var rows = options.Where(r => (r.Author.Account.Length == 0 || key is null || (r.Author.Group ?? "") == key) &&
                AuthorListFilter.Matches(r.Author, search.Text)).ToArray();
            list.ItemsSource = rows;
            list.SelectedItem = rows.FirstOrDefault(r => r.Author.Account == account) ?? rows.FirstOrDefault();
            count.Text = $"匹配 {rows.Count(r => r.Author.Account.Length > 0)} 位作者";
        }
        search.TextChanged += (_, _) => Refresh();
        group.SelectionChanged += (_, _) => Refresh();
        list.SelectionChanged += (_, _) => accept.IsEnabled = list.SelectedItem is not null;
        list.MouseDoubleClick += (_, e) => { if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is ListBoxItem) Commit(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && list.SelectedItem is not null) { e.Handled = true; Commit(); } };
        Loaded += (_, _) => search.Focus();
        Refresh();
    }

    private void Commit()
    {
        if (list.SelectedItem is not Row row) return;
        choice = row.Author;
        DialogResult = true;
    }
}

