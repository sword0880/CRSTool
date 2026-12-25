using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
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
    private sealed record Row(Author Author, string Metric);
    private readonly ListBox list = new();
    private readonly TextBox search = new() { MinHeight = 36, MaxLength = 120, Padding = new Thickness(10, 5, 10, 5), FontSize = 13 };
    private readonly ComboBox group = new() { MinHeight = 36, FontSize = 13, Padding = new Thickness(9, 4, 8, 4) };
    private readonly TextBlock count = new() { VerticalAlignment = VerticalAlignment.Center };
    private Author? choice;

    internal static Author? Choose(Window? owner, Author[] authors, Author? selected, Func<Author, string>? label = null)
    {
        var picker = new AuthorPicker(owner, authors, selected, label);
        return picker.ShowDialog() == true ? picker.choice : null;
    }

    private AuthorPicker(Window? owner, Author[] authors, Author? selected, Func<Author, string>? label)
        : base(owner, "选择作者", 660)
    {
        SizeToContent = SizeToContent.Manual;
        Width = 660;
        Height = 560;
        MinWidth = 480;
        MinHeight = 380;
        MaxWidth = 900;
        MaxHeight = 820;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;

        var options = authors.Select(author =>
        {
            var fullLabel = label?.Invoke(author) ?? (author.Account.Length == 0 ? author.Name : $"{author.Name} · {author.Account}");
            var metric = fullLabel.Replace(author.Name, "", StringComparison.Ordinal).Replace(author.Account, "", StringComparison.Ordinal)
                .Replace("·", "", StringComparison.Ordinal).Trim();
            return new Row(author, metric);
        }).ToArray();

        group.ItemsSource = new[] { new GroupChoice(null, "全部分组"), new GroupChoice("", "未分组") }
            .Concat(authors.Where(author => author.Account.Length > 0 && !string.IsNullOrEmpty(author.Group))
                .Select(author => author.Group!).Distinct().Order(StringComparer.CurrentCulture)
                .Select(name => new GroupChoice(name, name))).ToArray();
        group.DisplayMemberPath = nameof(GroupChoice.Label);
        group.SelectedIndex = 0;

        AutomationProperties.SetName(search, "搜索作者名称或账号 ID");
        AutomationProperties.SetName(group, "作者分组");
        AutomationProperties.SetName(list, "匹配作者");
        search.ToolTip = "输入作者名称或账号 ID";
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(list, true);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);

        var toolbar = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var searchLabel = new TextBlock { Text = "作者名称或账号 ID", FontSize = 12, Margin = new Thickness(1, 0, 0, 6) };
        searchLabel.SetResourceReference(TextBlock.ForegroundProperty, "BrandTextSecondaryBrush");
        Grid.SetRow(searchLabel, 0);
        Grid.SetColumn(searchLabel, 0);
        toolbar.Children.Add(searchLabel);

        var groupLabel = new TextBlock { Text = "作者分组", FontSize = 12, Margin = new Thickness(12, 0, 0, 6) };
        groupLabel.SetResourceReference(TextBlock.ForegroundProperty, "BrandTextSecondaryBrush");
        Grid.SetRow(groupLabel, 0);
        Grid.SetColumn(groupLabel, 1);
        toolbar.Children.Add(groupLabel);

        Grid.SetRow(search, 1);
        Grid.SetColumn(search, 0);
        toolbar.Children.Add(search);
        group.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetRow(group, 1);
        Grid.SetColumn(group, 1);
        toolbar.Children.Add(group);

        list.ItemTemplate = CreateRowTemplate();
        list.ItemContainerStyle = CreateRowStyle();

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var accept = Action("选择", Commit);
        accept.MinWidth = 84;
        accept.Height = 36;
        var cancel = Action("取消", Close);
        cancel.MinWidth = 84;
        cancel.Height = 36;
        cancel.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(accept);
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        count.SetResourceReference(TextBlock.ForegroundProperty, "BrandTextSecondaryBrush");
        footer.Children.Add(count);

        var layout = new DockPanel { Margin = new Thickness(22), LastChildFill = true };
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
            var rows = options.Where(row =>
                (row.Author.Account.Length == 0 || key is null || (row.Author.Group ?? "") == key) &&
                AuthorListFilter.Matches(row.Author, search.Text)).ToArray();
            list.ItemsSource = rows;
            list.SelectedItem = rows.FirstOrDefault(row => row.Author.Account == account) ?? rows.FirstOrDefault();
            count.Text = $"匹配 {rows.Count(row => row.Author.Account.Length > 0)} 位作者";
            accept.IsEnabled = list.SelectedItem is not null;
        }

        search.TextChanged += (_, _) => Refresh();
        group.SelectionChanged += (_, _) => Refresh();
        list.SelectionChanged += (_, _) => accept.IsEnabled = list.SelectedItem is not null;
        list.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(list, source) is ListBoxItem) Commit();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && list.SelectedItem is not null) { e.Handled = true; Commit(); }
        };
        Loaded += (_, _) => search.Focus();
        Refresh();
    }

    private static DataTemplate CreateRowTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetValue(FrameworkElement.MinHeightProperty, 46d);
        grid.AppendChild(new FrameworkElementFactory(typeof(ColumnDefinition)));
        var metricColumn = new FrameworkElementFactory(typeof(ColumnDefinition));
        metricColumn.SetValue(ColumnDefinition.WidthProperty, new GridLength(150));
        grid.AppendChild(metricColumn);
        var accountColumn = new FrameworkElementFactory(typeof(ColumnDefinition));
        accountColumn.SetValue(ColumnDefinition.WidthProperty, new GridLength(128));
        grid.AppendChild(accountColumn);

        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding("Author.Name"));
        name.SetValue(TextBlock.FontSizeProperty, 13d);
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        name.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetResourceReference(TextBlock.ForegroundProperty, "BrandTextPrimaryBrush");
        grid.AppendChild(name);

        var metric = new FrameworkElementFactory(typeof(TextBlock));
        metric.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Metric)));
        metric.SetValue(Grid.ColumnProperty, 1);
        metric.SetValue(TextBlock.FontSizeProperty, 12d);
        metric.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        metric.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center);
        metric.SetResourceReference(TextBlock.ForegroundProperty, "BrandTextSecondaryBrush");
        grid.AppendChild(metric);

        var account = new FrameworkElementFactory(typeof(TextBlock));
        account.SetBinding(TextBlock.TextProperty, new Binding("Author.Account"));
        account.SetValue(Grid.ColumnProperty, 2);
        account.SetValue(TextBlock.FontSizeProperty, 12d);
        account.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        account.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Right);
        account.SetResourceReference(TextBlock.ForegroundProperty, "BrandTextHintBrush");
        grid.AppendChild(account);

        return new DataTemplate { VisualTree = grid };
    }

    private static Style CreateRowStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 2, 12, 2)));
        style.Setters.Add(new Setter(Control.MarginProperty, new Thickness(0, 0, 0, 3)));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromArgb(18, 70, 110, 170))));
        style.Triggers.Add(hover);
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromArgb(32, 70, 110, 170))));
        style.Triggers.Add(selected);
        return style;
    }

    private void Commit()
    {
        if (list.SelectedItem is not Row row) return;
        choice = row.Author;
        DialogResult = true;
    }
}
