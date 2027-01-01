using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CRS.Plugins.XueqiuWatch.Core;

internal static class WatchEditorChecks
{
    internal static IEnumerable<T> Elements<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match) yield return match;
            foreach (var item in Elements<T>(child)) yield return item;
        }
    }

    internal static async Task RunAsync(string path, string directory)
    {
        Directory.CreateDirectory(directory);
        var assembly = Assembly.LoadFrom(Path.GetFullPath(path));
        Type Plugin(string name) => assembly.GetType("CRS.Plugins.XueqiuWatch.Wpf." + name, true)!;
        var client = Activator.CreateInstance(Plugin("WorkerWatchClient"), true);
        var token = new CancellationToken(true);
        var groups = new[] { "合成分组" };
        var author = new Author("123456", "合成作者");
        Window Create(string name, params object?[] args) => (Window)Activator.CreateInstance(Plugin(name),
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, args, null)!;

        var directoryRows = Enumerable.Range(0, 1000).Select(i =>
            new Author($"{100000+i}", $"合成作者 {i}") { Group = i % 2 == 0 ? "甲组" : "乙组" }).ToArray();
        var picker = Create("AuthorPicker", null, directoryRows, null, null);
        picker.ShowActivated = false;
        picker.Opacity = 0;
        picker.Width = picker.MinWidth;
        picker.Height = picker.MinHeight;
        ((Panel)picker.Content).Background = picker.Background;
        picker.Show();
        picker.UpdateLayout();
        var list = Elements<ListBox>(picker).Single();
        var search = Elements<TextBox>(picker).Single();
        var group = Elements<ComboBox>(picker).Single();
        var accept = Elements<Button>(picker).Single(b => Equals(b.Content, "选择"));
        if (list.Items.Count != 1000 || list.ItemContainerGenerator.ContainerFromIndex(999) != null)
            throw new Exception("作者选择器未虚拟化");
        group.SelectedIndex = 2;
        if (list.Items.Count != 500) throw new Exception("作者分组筛选错误");
        search.Text = "无此作者";
        if (list.Items.Count != 0 || accept.IsEnabled) throw new Exception("无匹配仍允许选择");
        search.Clear();
        await WorkspaceWindowChecks.CheckCompactDpiAsync(picker, directory, "picker", () =>
        {
            if (list.Items.Count != 500 || !accept.IsEnabled) throw new Exception("作者筛选未恢复");
        });
        // 分组和取消控件的 Enter 不应被窗口提前当成提交作者。
        foreach (var control in new Control[] { group, Elements<Button>(picker).Single(b => Equals(b.Content, "取消")) })
        {
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(picker), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            control.RaiseEvent(key);
            if (picker.GetType().GetField("choice", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(picker) != null)
                throw new Exception("错误提交作者");
        }
        picker.Close();
        var text = string.Concat(Enumerable.Repeat("合成只读正文。", 200));
        await Check("opinion", Create("OpinionEditor", null, Array.Empty<Author>(), Array.Empty<Security>(),
            null, client, token, null, null, null), "保存观点", "请选择作者。");
        await Check("author", Create("AuthorDetailsEditor", null, author, groups, client, token, new[] { author }));
        await Check("portfolio", Create("PortfolioSettingsEditor", null, "添加组合", groups, null, true, "添加"), "添加", null);
        await Check("body", Create("PostBodyViewer", null, new PostBodyRequest(), null, null, client, token));

        var info = new PostBodyInfo(1, text.Length, "", DateTimeOffset.Parse("2026-12-31T06:30:00Z"));
        var document = Activator.CreateInstance(Plugin("PostBodyDocument"), info, text);
        await Check("read", Create("PostBodyViewer", null, new PostBodyRequest(), document, null, client, token));
        await Check("group", Create("AuthorEditor+GroupEditor", null, groups));

        async Task Check(string route, Window window, string? invalidAction = null, string? message = null)
        {
            window.Opacity = 0;
            window.ShowActivated = false;
            ((Panel)window.Content).Background = window.Background;
            window.Show();
            window.UpdateLayout();
            WorkspaceWindowChecks.Capture(window, Path.Combine(directory, route + "-normal.png"));
            window.SizeToContent = SizeToContent.Manual;
            window.Height = Math.Min(420, window.ActualHeight);
            await window.Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var cancel = Elements<Button>(window).Single(b => b.Content is "取消" or "关闭");
            var scroll = Elements<ScrollViewer>(window).Single(s => s.Content is StackPanel);
            if (invalidAction != null)
            {
                // 仅用缺少作者或组合代码的无效输入，不能产生保存请求。
                Elements<Button>(window).Single(b => Equals(b.Content, invalidAction)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
            }
            var error = (TextBlock)window.GetType().BaseType!.GetProperty("ErrorText", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            void Verify()
            {
                var root = (FrameworkElement)window.Content;
                bool Visible(FrameworkElement element)
                {
                    var y = element.TranslatePoint(new Point(), root).Y;
                    return element.IsVisible && y >= -1 && y + element.ActualHeight <= root.ActualHeight + 1;
                }
                if (!Visible(cancel) || !cancel.IsEnabled || !cancel.IsCancel || (invalidAction != null &&
                    (!Visible(error) || string.IsNullOrWhiteSpace(error.Text) || (message != null && error.Text != message))))
                    throw new Exception($"{route} 操作或错误提示越界，关闭按钮 Y={cancel.TranslatePoint(new Point(), root).Y}，视口={root.ActualHeight}");
                if (route == "read" && !Elements<TextBox>(window).Any(t => t.IsReadOnly && t.Text == text))
                    throw new Exception("合成原帖只读正文不完整");
                if (route == "author" && !Elements<TextBox>(window).Any(t => t.IsReadOnly && t.Text == author.Account))
                    throw new Exception("作者账号未锁定");
            }
            await WorkspaceWindowChecks.CheckCompactDpiAsync(window, directory, route, Verify);
            scroll.ScrollToBottom();
            window.UpdateLayout();
            Verify();
            window.Close();
        }
    }
}
