using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using CRS.Worker.Ipc;

internal static class ScreeningWindowChecks
{
    internal static async Task RunAsync(string path, string directory)
    {
        Directory.CreateDirectory(directory);
        var assembly = Assembly.LoadFrom(Path.GetFullPath(path));
        Type Plugin(string name) => assembly.GetType("CRS.Plugins.EquityResearch.Wpf." + name, true)!;
        var available = false;
        var requests = new List<string>();
        int? size = null;
        bool hk = false, denied = false, withMentions = false;
        object? Fixture(string operation, JsonElement request, int total)
        {
            var runId = hk ? "HK-test" : "CN-test";
            var parameters = new Dictionary<string,decimal>
            {
                [hk ? "minHkdCap" : "minMarketCap"] = 1200000000, ["maxPe"] = 15,
                ["minYield"] = 0.035m, ["minPayoutFinancial"] = 0.3m, ["maxReceivableGap"] = 0.1m,
                ["portfolioSize"] = 25, ["maxPerIndustry"] = 3, ["keepRank"] = 35,
                ["未识别的长参数需要完整保留原始名称和数值"] = 123456789.1234m
            };
            var run = new
            {
                runId, asOf = "2026-12-31", ruleVersion = hk ? "hk-value-v1" : "cn-test",
                total = total + 10, eligible = total, missing = 2, portfolioBuilt = false, parameters,
                counts = new[] { new { ruleId = "R01", failed = 3, missing = 2, notCollected = 1 } },
                changes = Array.Empty<object>()
            };
            switch (operation)
            {
                case "GetRun": return run;
                case "GetHongKong": return new { status = "Succeeded", securities = total+10, processed = total+10, attempted = DateTimeOffset.UnixEpoch, run };
                case "GetRows":
                    int offset = request.GetProperty("offset").GetInt32();
                    int count = Math.Min(request.GetProperty("limit").GetInt32(), total - offset);
                    return new { runId, offset, total, rows = Enumerable.Range(offset + 1, count).Select(i =>
                        new { code = hk ? $"HK.{i:D5}" : $"{600000+i}.SH", name = $"测试证券{i}", eligible = true, isFinancial = false, cycleReview = false }) };
                case "GetCoverage": return Array.Empty<object>();
                case "GetPortfolio": case "GetHongKongPortfolio": return null;
                default: throw new Exception(operation);
            }
        }
        Task<BackgroundResponse> Read(BackgroundRequest request, CancellationToken token)
        {
            using var json = JsonDocument.Parse(request.Payload!);
            var operation = json.RootElement.GetProperty("operation").GetString()!;
            requests.Add(request.Command + "/" + operation);
            if (size is int total)
            {
                var voice = operation == "mention-index";
                var payload = voice ? JsonSerializer.Serialize(new
                {
                    mentionIndex = json.RootElement.GetProperty("filter").GetProperty("stockKeys").EnumerateArray()
                        .Select(key => key.GetString())
                        .Where(key => withMentions && (key == "港股:00001" || key == "港股:00002"))
                        .Select(key => new { key, people = 1, names = new[] { "合成作者" },
                            latest = key == "港股:00001" ? "2026-12-30T01:00:00Z" : "2026-12-29T01:00:00Z" })
                }) :
                    JsonSerializer.Serialize(new { version = 1, data = Fixture(operation, json.RootElement, total) });
                return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId,
                    voice && denied ? "Forbidden" : "Ok", Payload: payload));
            }
            return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId,
                available ? "Ok" : "Maintenance", Payload: operation == "GetCoverage" ?
                    """{"version":1,"data":[]}""" : """{"version":1,"data":null}"""));
        }
        var client = Activator.CreateInstance(Plugin("ScreeningClient"),
            (Func<BackgroundRequest, CancellationToken, Task<BackgroundResponse>>)Read)!;
        var page = (UserControl)Activator.CreateInstance(Plugin("ScreeningPage"), client, CancellationToken.None)!;
        T View<T>(string name) where T : FrameworkElement => (T)page.FindName(name);
        var window = new Window { Content=page, Width=1040, Height=640, WindowStyle=WindowStyle.None, ResizeMode=ResizeMode.NoResize,
            ShowActivated=false, ShowInTaskbar=false, Opacity=0 };
        page.Background = (System.Windows.Media.Brush)page.FindResource("BrandCanvasBrush");
        window.Show();
        await window.Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var tabs = View<TabControl>("Sections");
        tabs.SelectedItem = View<TabItem>("PortfolioTab");
        window.UpdateLayout();
        var hint = View<TextBlock>("PortfolioHint");
        var status = View<TextBlock>("Status");
        var refresh = View<Button>("Refresh");
        var market = View<ListBox>("Market");
        void CheckFailure()
        {
            if (!hint.IsVisible || !hint.Text.Contains("尚未读取") || hint.Text.Contains("暂无") || !status.Text.Contains("维护") ||
                !refresh.IsEnabled || View<Button>("Export").IsEnabled || View<FrameworkElement>("Filters").IsEnabled)
                throw new Exception($"读取失败反馈异常 {hint.Text} / {status.Text}");
        }
        WorkspaceWindowChecks.Capture(window, Path.Combine(directory, "initial.png"));
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window, directory, "maintenance", CheckFailure);
        available = true;
        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        tabs.SelectedIndex = 0;
        window.UpdateLayout();
        if (!View<TextBlock>("Empty").Text.Contains("暂无筛选记录") || !status.Text.Contains("尚未生成") || !hint.Text.Contains("暂无 A 股筛选记录"))
            throw new Exception("恢复后未区分空记录");
        window.Width=1280;
        window.Height=800;
        await window.Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        WorkspaceWindowChecks.Capture(window, Path.Combine(directory, "empty.png"));
        available = false;
        tabs.SelectedItem = View<TabItem>("PortfolioTab");
        market.SelectedIndex = 1;
        window.UpdateLayout();
        CheckFailure();
        available = true;
        refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!hint.Text.Contains("港股筛选批次") || !status.Text.Contains("尚无港股数据") || !requests.SequenceEqual(new[] {
            "QueryPlugin/GetRun", "QueryPlugin/GetRun", "QueryPlugin/GetCoverage",
            "QueryPlugin/GetHongKong", "QueryPlugin/GetHongKong" }))
            throw new Exception($"{status.Text} / {string.Join(",",requests)}");
        void Click(string name)
        {
            var button = View<Button>(name);
            if (!button.IsEnabled || !button.IsVisible) throw new Exception($"操作不可用 {name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
        }
        var range = View<TextBlock>("Range");
        var listHint = View<TextBlock>("ListHint");
        var stocks = View<DataGrid>("Stocks");
        var panel = View<Expander>("ParameterPanel");
        var counts = View<DataGrid>("Counts");
        void CheckPage(string expected, int rows, bool previous, bool next)
        {
            if (range.Text != expected || stocks.Items.Count != rows || View<StackPanel>("Pager").IsVisible != (previous || next)
                || View<Button>("Previous").IsEnabled != previous || View<Button>("Next").IsEnabled != next
                || listHint.Text.Length == 0 || (string)listHint.ToolTip != listHint.Text ||
                listHint.TranslatePoint(new Point(listHint.ActualWidth,0),page).X >= range.TranslatePoint(new Point(),page).X ||
                stocks.ActualHeight < 100 || stocks.TranslatePoint(new Point(0,stocks.ActualHeight),page).Y > range.TranslatePoint(new Point(),page).Y)
                throw new Exception($"分页异常 {range.Text} / {stocks.Items.Count} / {listHint.Text} / {status.Text}");
        }
        tabs.SelectedIndex = 0;
        size = 0;
        market.SelectedIndex = 0;
        window.UpdateLayout();
        CheckPage("共 0 只",0,false,false);
        size = 205;
        Click("Refresh");
        CheckPage("1–205 / 共 205 只",205,false,false);
        WorkspaceWindowChecks.Capture(window, Path.Combine(directory,"single.png"));
        window.Width=820;
        window.Height=540;
        size = 501;
        Click("Refresh");
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,"pages",() =>
        {
            CheckPage("1–250 / 共 501 只",250,false,true);
            foreach (var name in new[]{"Previous","Next"})
            {
                var b = View<Button>(name);
                if (!b.Focusable || !b.IsTabStop || b.ActualWidth < 32 || b.ActualHeight < 32 ||
                    AutomationProperties.GetName(b) != (string)b.ToolTip || !ToolTipService.GetShowOnDisabled(b))
                    throw new Exception(name);
            }
        });
        Click("Next");
        CheckPage("251–500 / 共 501 只",250,true,true);
        Click("Next");
        CheckPage("501–501 / 共 501 只",1,true,false);
        Click("Previous");
        CheckPage("251–500 / 共 501 只",250,true,true);
        tabs.SelectedIndex = 2;
        window.UpdateLayout();
        var height = counts.ActualHeight;
        if (panel.IsExpanded || !panel.IsVisible || !AutomationProperties.GetName(panel).Contains("cn-test"))
            throw new Exception("首次参数状态或版本不正确");
        panel.IsExpanded = true;
        window.UpdateLayout();
        void CheckRules()
        {
            if (!panel.IsExpanded || counts.Items.Count != 1 || counts.ActualHeight < 84 || counts.ActualHeight >= height ||
                View<ItemsControl>("ParameterGroups").Items.Count != 4)
                throw new Exception($"规则表可视区 {counts.ActualHeight} / {height}");
        }
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,"rules",CheckRules);
        hk = true;
        market.SelectedIndex = 1;
        tabs.SelectedIndex = 2;
        window.UpdateLayout();
        if (panel.IsExpanded || !AutomationProperties.GetName(panel).Contains("hk-value-v1") ||
            !View<TextBlock>("MarketNote").Text.Contains("本批次未含财报规则")) throw new Exception("港股参数未重置");
        panel.IsExpanded = true;
        window.UpdateLayout();
        CheckRules();
        panel.IsExpanded = false;
        tabs.SelectedIndex = 0;
        window.UpdateLayout();
        CheckPage("1–250 / 共 501 只",250,false,true);
        if (status.IsVisible || !listHint.Text.Contains("股息率")) throw new Exception("港股口径");
        WorkspaceWindowChecks.Capture(window,Path.Combine(directory,"hk.png"));
        denied = true;
        tabs.SelectedItem = View<TabItem>("VoiceTab");
        window.UpdateLayout();
        var info = View<Button>("VoiceInfo");
        var help = View<TextBlock>("VoiceHelp");
        if (help.IsVisible || (string)info.ToolTip != help.Text || !info.IsTabStop || !info.Focusable ||
            AutomationProperties.GetHelpText(info) != help.Text || !help.Text.Contains("采集缺口"))
            throw new Exception("观点说明入口");
        Click("VoiceInfo");
        if (!View<TextBlock>("VoiceHint").Text.Contains("未取得完整结果") || !help.IsVisible || !status.IsVisible || !status.Text.Contains("权限") || !AutomationProperties.GetName(info).Contains("收起"))
            throw new Exception("说明遮挡权限错误 " + status.Text);
        WorkspaceWindowChecks.Capture(window,Path.Combine(directory,"voice-denied.png"));
        Click("VoiceInfo");
        denied = false;
        Click("VoiceBatch");
        if (help.IsVisible || status.IsVisible || !View<TextBlock>("VoiceHint").Text.Contains("未见追踪作者提及"))
            throw new Exception("观点恢复失败 " + status.Text);
        WorkspaceWindowChecks.Capture(window,Path.Combine(directory,"voice.png"));
        withMentions = true;
        Click("VoiceBatch");
        var voices = View<DataGrid>("VoiceStocks");
        if (voices.Items.Count != 2) throw new Exception("合成观点行缺失 " + status.Text);
        voices.SelectedIndex = 0;
        window.UpdateLayout();
        var second = (DataGridRow)voices.ItemContainerGenerator.ContainerFromIndex(1);
        var links = DatePickerStyleChecks.Descendants(second).OfType<Button>().ToArray();
        var detail = links.Single(b => Equals(b.Content, "查看观点"));
        void PreviewKey(UIElement source, Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window)!,Environment.TickCount,key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            source.RaiseEvent(args);
            if (!args.Handled) throw new Exception($"按键未处理 {key}");
        }
        // 第一行仍选中时，从第二行操作按钮发出 Enter，不移动桌面键盘焦点。
        PreviewKey(detail, Key.Enter);
        window.UpdateLayout();
        var heading = View<TextBlock>("VoiceHeading");
        if (!heading.Text.Contains("HK.00002") || voices.SelectedIndex != 1 || !View<Border>("VoiceOverlay").IsVisible)
            throw new Exception($"键盘打开了错误证券 {heading.Text}");
        PreviewKey(View<Button>("VoiceBack"),Key.Escape);
        window.UpdateLayout();
        if (View<Border>("VoiceOverlay").IsVisible || !voices.IsEnabled || voices.SelectedIndex != 1)
            throw new Exception("Esc 未关闭详情或丢失选中行");
        if (links.Length != 3 || links.Any(b => !b.IsTabStop || !b.Focusable ||
            !AutomationProperties.GetName(b).Contains("HK.00002") || !Equals(b.ToolTip,AutomationProperties.GetName(b))) ||
            !links.Any(b => AutomationProperties.GetName(b).Contains("1 人提及")))
            throw new Exception("观点行操作缺少证券或人数说明");
        // 如果按键来自表格本身，沿用已选行。
        voices.SelectedIndex = 0;
        PreviewKey(voices, Key.Enter);
        if (!heading.Text.Contains("HK.00001")) throw new Exception("选中行回车未打开当前证券");
        PreviewKey(View<Button>("VoiceBack"),Key.Escape);
        await Task.Delay(150);
        if (requests.Any(r => r.EndsWith("/author-directory"))) throw new Exception("快速返回仍读取详情");
        window.UpdateLayout();
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,"voice-return",() =>
        {
            var row = (DataGridRow)voices.ItemContainerGenerator.ContainerFromIndex(1);
            var actions = DatePickerStyleChecks.Descendants(row).OfType<Button>().ToArray();
            if (actions.Length != 3) throw new Exception("观点操作缺失");
            foreach (var button in actions)
            {
                var top = button.TranslatePoint(new Point(),row).Y;
                if (top < -0.5 || button.ActualHeight < 32 || top + button.ActualHeight > row.ActualHeight + 0.5)
                    throw new Exception($"观点操作越界 Top={top} Height={button.ActualHeight} Row={row.ActualHeight}");
            }
        });
        Console.WriteLine("PASS 雪球观点 Enter 按来源行打开、按选择回退、Esc 取消与行操作名称");
        size = 205;
        tabs.SelectedIndex = 0;
        window.UpdateLayout();
        Click("Refresh");
        CheckPage("1–205 / 共 205 只",205,false,false);
        size = 0;
        Click("Refresh");
        CheckPage("共 0 只",0,false,false);
        if (!status.Text.Contains("筛选条件")) throw new Exception("空清单提示");
        window.Close();
        Console.WriteLine("PASS A 股及港股 0/205/501、分页返回、折叠规则、观点说明和权限拒绝恢复");
        Console.WriteLine("PASS A 股和港股读取失败、恢复及只读请求序列");
    }
}
