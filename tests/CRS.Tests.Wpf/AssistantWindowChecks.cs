using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;
using CRS.DesktopClient.Views.AI;
using CRS.DesktopClient.Views.Pages.AI;
using UiButton = Wpf.Ui.Controls.Button;

internal static class AssistantWindowChecks
{
    internal static async Task RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var service = new SettingsViewChecks.ModelService();
        await service.SaveDefaultAsync("deepseek", "deepseek-flash", "synthetic", default);
        var history = new SettingsViewChecks.ChatHistory();
        var shell = new ShellViewModel(new FakeUseCases(), new SilentInteraction(), new SettingsViewChecks.Settings(),
            aiModels: service, aiHistory: history);
        var model = shell.AiAssistant;
        var owner = new MainWindow(shell, false, () => true, _ => { })
        {
            Width = 1040, Height = 640, Opacity = 0, ShowActivated = false, ShowInTaskbar = false
        };
        owner.Show();
        var blue = ((SolidColorBrush)owner.FindResource("BrandWorkspaceActionBrush")).Color;
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(blue, Wpf.Ui.Appearance.ApplicationTheme.Light);
        async Task Settle() => await owner.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        model.Prompt = "如何区分现金流和投资收益？";
        await model.AskCommand.ExecuteAsync(null);
        if (model.Entries.Count != 1) throw new Exception("模拟回复缺失 " + model.Status);
        // 使用实际动态菜单行，不调用会抢占前台焦点的 ContextMenu.IsOpen。
        if (!owner.Navigate("history")) throw new Exception("历史入口不可达");
        await Settle();
        var navigation = (Wpf.Ui.Controls.NavigationView)owner.FindName("Navigation");
        var group = navigation.MenuItems.OfType<Wpf.Ui.Controls.NavigationViewItem>()
            .Single(i => Equals(i.Content, "导入与记录"));
        var rows = new StackPanel { Background = (Brush)owner.FindResource("BrandSurfaceBrush") };
        foreach (var item in group.MenuItems.OfType<Wpf.Ui.Controls.NavigationViewItem>())
            rows.Children.Add(owner.CreateCompactNavigationRow(item));
        var previewMenu = new Window { Owner = owner, Content = rows, Width = 285, Height = 140,
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        previewMenu.Show();
        await Settle();
        var current = rows.Children.OfType<MenuItem>().Single(r => r.IsChecked);
        var mark = (System.Windows.Shapes.Path)current.Template.FindName("CurrentPageMark", current);
        if (!mark.IsVisible || !Equals(mark.Stroke, owner.FindResource("BrandWorkspaceActionBrush")) ||
            !Equals(current.Header, "导入历史") || rows.Children.Count != 3)
            throw new Exception("动态菜单当前项不正确");
        WorkspaceWindowChecks.Capture(previewMenu, Path.Combine(directory, "navigation-rows.png"));
        previewMenu.Close();
        history.Older = [new(Guid.NewGuid(), "模拟历史 · 较长标题用于核对选中状态和菜单", DateTimeOffset.UnixEpoch, "demo")];
        if (!owner.Navigate("ai-history")) throw new Exception("助手历史路由失败");
        await Settle();
        var page = WorkspaceWindowChecks.Find<AiChatHistoryPage>(owner) ?? throw new Exception("页面未载入");
        var list = (ListBox)page.FindName("HistoryList");
        var resume = (UiButton)page.FindName("ContinueChatButton");
        list.SelectedIndex = 0;
        await Settle();
        SettingsViewChecks.VerifyTranscriptColors(page);
        await WorkspaceWindowChecks.CheckCompactDpiAsync(owner, directory, "history", () =>
        {
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var surface = (Border)row.Template.FindName("RowSurface", row);
            var actions = WorkspaceWindowChecks.Find<UiButton>(row);
            if (!Equals(surface.Background, owner.FindResource("BrandWorkspaceTagBrush")) ||
                actions?.ContextMenu?.Items[0] is not MenuItem { Header: "删除会话" } ||
                resume.Background is not SolidColorBrush brush || brush.Color != blue)
                throw new Exception("会话选中、操作菜单或继续对话按钮异常");
            if (!resume.IsVisible || !resume.IsEnabled || list.Items.Count != 2 ||
                WorkspaceWindowChecks.Find<AiChatTranscript>(page)?.Entries?.Cast<object>().Count() != 1)
                throw new Exception("对话内容或继续入口异常");
        });
        list.SelectedIndex = 1;
        await Settle();
        if (resume.IsEnabled || shell.AiHistory.Conversation != null) throw new Exception("失效会话仍可继续");
        shell.AiHistory.Query = "无此内容";
        await shell.AiHistory.RefreshAsync();
        await Settle();
        if (list.Items.Count != 0 || !((TextBlock)page.FindName("HistoryPrompt")).IsVisible)
            throw new Exception("搜索无结果时仍显示旧内容");
        shell.AiHistory.Query = "";
        await shell.AiHistory.RefreshAsync();
        list.SelectedIndex = 0;
        await Settle();
        resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        var launcher = (UiButton)owner.FindName("AiAssistantLauncher");
        var dock = (Border)owner.FindName("AiAssistantDock");
        var host = (ContentControl)owner.FindName("AiAssistantDockContent");
        var panel = (AiAssistantPanel)host.Content;
        if (!dock.IsVisible || !panel.IsVisible) throw new Exception("无法恢复停靠助手");
        void CheckLauncher(bool open)
        {
            var name = open ? "收起小财牛助手" : "打开小财牛助手";
            var symbol = open ? Wpf.Ui.Controls.SymbolRegular.ChevronDown20 : Wpf.Ui.Controls.SymbolRegular.Chat24;
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(launcher)!;
            if (!launcher.IsVisible || !launcher.IsEnabled || !launcher.Focusable || !launcher.IsTabStop ||
                launcher.ActualWidth < 32 || launcher.ActualHeight < 28 || !Equals(launcher.ToolTip, name) ||
                peer.GetName() != name || launcher.Icon is not Wpf.Ui.Controls.SymbolIcon icon || icon.Symbol != symbol ||
                dock.IsVisible != open || panel.IsVisible != open)
                throw new Exception($"助手入口状态不符，预期 {name}，实际 {peer.GetName()} / {launcher.ToolTip}");
        }

        static void Invoke(UiButton button)
        {
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(button)!;
            ((System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(
                System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
        }

        CheckLauncher(true);
        var collapse = (UiButton)panel.FindName("CollapseButton");
        var prompt = (TextBox)panel.FindName("PromptInput");
        foreach (var (width, height) in new[] { (1040, 640), (1280, 800) })
        {
            owner.Width = width;
            owner.Height = height;
            await Settle();
            Invoke(collapse);
            await Settle();
            CheckLauncher(false);
            if (System.Windows.Input.FocusManager.GetFocusedElement(owner) != launcher)
                throw new Exception("收起助手后逻辑焦点未回到入口");
            WorkspaceWindowChecks.Capture(owner, Path.Combine(directory, $"closed-{width}.png"));
            Invoke(launcher);
            await Settle();
            CheckLauncher(true);
            if (System.Windows.Input.FocusManager.GetFocusedElement(owner) != prompt)
                throw new Exception("打开助手后逻辑焦点未进入输入框");
            WorkspaceWindowChecks.Capture(owner, Path.Combine(directory, $"open-{width}.png"));
            Invoke(launcher);
            await Settle();
            CheckLauncher(false);
            owner.OpenAiAssistant();
            collapse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
            CheckLauncher(false);
            if (System.Windows.Input.FocusManager.GetFocusedElement(owner) != launcher)
                throw new Exception("迟到的输入框聚焦抢走入口焦点");
            Invoke(launcher);
            await Settle();
            CheckLauncher(true);
        }
        Console.WriteLine("PASS 助手入口 1040/1280 DIP：历史恢复、UIA 开关、图标、提示、名称、逻辑焦点和快速收起");
        owner.Width = 1040;
        owner.Height = 640;
        await Settle();
        WorkspaceWindowChecks.Capture(owner, Path.Combine(directory, "dock.png"));
        // 用正式窗口构造逻辑，显示前取消置顶与激活，避免接管用户桌面。
        dock.Visibility = Visibility.Collapsed;
        host.Content = null;
        panel.SetDetached(true);
        var floating = owner.CreateAiFloatingWindow(panel);
        if (!floating.Topmost || floating.Owner != owner || floating.ShowInTaskbar) throw new Exception("浮窗归属异常");
        floating.Topmost = false;
        floating.Opacity = 0;
        floating.ShowActivated = false;
        floating.Show();
        var files = Enumerable.Range(1, 5).Select(i => Path.Combine(directory, $"合成附件-{i}.txt")).ToArray();
        files[1] = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "同名")).FullName, Path.GetFileName(files[0]));
        for (var i = 0; i < files.Length; i++) await File.WriteAllTextAsync(files[i], $"模拟内容 {i} " + Path.GetFileName(files[i]));
        await model.AddAttachmentsAsync(files);
        var jpeg = new JpegBitmapEncoder();
        jpeg.Frames.Add(BitmapFrame.Create(new RenderTargetBitmap(64, 32, 96, 96, PixelFormats.Pbgra32)));
        using var stream = new MemoryStream();
        jpeg.Save(stream);
        model.AttachScreenshot(stream.ToArray());
        model.Prompt = string.Join(Environment.NewLine, Enumerable.Repeat("合成长草稿，测试多行输入和滚动。", 8));
        await Settle();
        if (!model.HasScreenshot || model.KeepScreenshot || model.Attachments.Count != 5)
            throw new Exception("合成附件未加载 " + model.Status);
        WorkspaceWindowChecks.Capture(floating, Path.Combine(directory, "floating.png"));
        floating.Width = floating.MinWidth;
        floating.Height = floating.MinHeight;
        await Settle();
        var send = WatchEditorChecks.Elements<UiButton>(panel).Single(b => AutomationProperties.GetName(b) == "发送消息");
        var preview = (ScrollViewer)panel.FindName("PreviewScroll");
        var summary = (TextBlock)panel.FindName("AttachmentSummary");
        UiButton[] CheckRemovers(bool editable)
        {
            var buttons = DatePickerStyleChecks.Descendants(panel).OfType<UiButton>()
                .Where(b => ReferenceEquals(b.Command, model.RemoveAttachmentCommand)).ToArray();
            if (buttons.Length != model.Attachments.Count) throw new Exception("附件按钮数量不符");
            for (int i = 0; i < buttons.Length; i++)
            {
                var button = buttons[i];
                var item = model.Attachments[i];
                var expected = $"移除第 {i + 1} 个附件，{item.FileName}";
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(button);
                if (peer?.GetName() != expected || !Equals(button.ToolTip, expected) || !Equals(button.CommandParameter, item.Id)
                    || button.IsEnabled != editable || !button.IsTabStop || !button.Focusable ||
                    button.ActualHeight < 32 || button.ActualWidth < 32)
                    throw new Exception($"附件按钮 {i + 1} 名称、提示、命令或状态异常，命中区域 {button.ActualWidth}×{button.ActualHeight}");
            }
            return buttons;
        }
        void CheckVisible(FrameworkElement element)
        {
            var point = element.TranslatePoint(new Point(), panel);
            if (!element.IsVisible || point.Y < 0 || point.X < 0 || point.X + element.ActualWidth > panel.ActualWidth + 1 ||
                point.Y + element.ActualHeight > panel.ActualHeight + 1)
                throw new Exception($"助手操作越界 {element.Name} 底部 {point.Y + element.ActualHeight} 可用高度 {panel.ActualHeight}");
        }
        await WorkspaceWindowChecks.CheckCompactDpiAsync(floating, directory, "draft", () =>
        {
            CheckRemovers(true);
            CheckVisible(send);
            CheckVisible(summary);
            CheckVisible((TextBox)panel.FindName("PromptInput"));
            if (!send.IsEnabled || summary.Text != "附件 5" || preview.ViewportHeight < 35 || preview.ScrollableHeight <= 0 ||
                WorkspaceWindowChecks.Find<AiChatTranscript>(panel) is not { ActualHeight: > 30 })
                throw new Exception("预览、对话或发送状态异常");
        });
        preview.ScrollToBottom();
        await Settle();
        if (preview.VerticalOffset < preview.ScrollableHeight - 1) throw new Exception("附件末项无法到达");
        WorkspaceWindowChecks.Capture(floating, Path.Combine(directory, "attachments-end.png"));
        model.Prompt = "等待取消";
        var pending = model.AskCommand.ExecuteAsync(null);
        await Settle();
        if (!model.Busy || send.IsEnabled || !model.CancelCommand.CanExecute(null)) throw new Exception("请求中仍可重复发送");
        var cancel = WatchEditorChecks.Elements<UiButton>(panel).Single(b => ReferenceEquals(b.Command, model.CancelCommand));
        CheckRemovers(false);
        CheckVisible(cancel);
        if (!cancel.IsEnabled || preview.VerticalOffset > 1 ||
            cancel.Appearance == Wpf.Ui.Controls.ControlAppearance.Primary)
            throw new Exception("请求进度未回到可见区域或取消按钮异常");
        WorkspaceWindowChecks.Capture(floating, Path.Combine(directory, "pending.png"));
        model.CancelCommand.Execute(null);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        if (model.Busy || !model.CanEditDraft || !model.Status.Contains("已取消") ||
            model.Prompt != "等待取消") throw new Exception("取消后没有恢复编辑");
        floating.Content = null;
        floating.Close();
        panel.SetDetached(false);
        host.Content = panel;
        owner.OpenAiAssistant();
        await Settle();
        if (model.Attachments.Count != 5 || !panel.IsVisible) throw new Exception("重新停靠丢失附件");
        var before = model.Attachments.Select(file => file.Id).ToArray();
        var second = CheckRemovers(true)[1];
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(second)!;
        var invoke = (System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!;
        invoke.Invoke();
        await Settle();
        if (!model.Attachments.Select(file => file.Id).SequenceEqual(before.Where(id => id != before[1])) ||
            summary.Text != "附件 4") throw new Exception("同名附件移除目标错误或计数未更新");
        CheckRemovers(true);
        Console.WriteLine("PASS 助手同名附件、UIA 调用、忙碌禁用与移除后重新编号");
        owner.PrepareLock();
        await Settle();
        if (launcher.IsVisible) throw new Exception("锁定仍显示助手入口");
        if (model.HasScreenshot || model.Attachments.Count != 0 || model.Entries.Count != 0 ||
            model.Prompt != "" || shell.AiHistory.Items.Count != 0 || dock.IsVisible) throw new Exception("锁定未清空助手");
        owner.Close();
    }
}
