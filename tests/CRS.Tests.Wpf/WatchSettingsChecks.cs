using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using CRS.Plugins.XueqiuWatch.Core;

internal static class WatchSettingsChecks
{
    internal static async Task RunAsync(string path, string directory)
    {
        Directory.CreateDirectory(directory);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var assembly = Assembly.LoadFrom(Path.GetFullPath(path));
        Type Plugin(string name) => assembly.GetType("CRS.Plugins.XueqiuWatch.Wpf." + name, true)!;
        object Create(string name, params object?[] args) => Activator.CreateInstance(Plugin(name), flags, null, args, null)!;
        var client = Create("WorkerWatchClient");
        var token = new CancellationToken(true);
        var type = assembly.GetType("CRS.Xueqiu.Settings.WatchSettingsWindow", true)!;
        var window = (Window)Activator.CreateInstance(type, flags, null, [null, client, CancellationToken.None, "港股", false], null)!;
        T View<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var feedback = View<TextBlock>("Feedback");
        var host = View<ContentControl>("FormHost");
        var save = View<Button>("SaveSettingsButton");
        var restore = View<Button>("SecondaryAction");
        var scroll = View<ScrollViewer>("SectionScroll");
        void Select(string name)
        {
            var navigation = View<TreeView>("SectionNavigation");
            navigation.Items.Cast<TreeViewItem>().SelectMany(g => g.Items.Cast<TreeViewItem>())
                .Single(t => Equals(t.Header, name)).IsSelected = true;
            window.UpdateLayout();
        }
        // 预置正式窗口的分类缓存，所有后台编辑器使用已取消会话，浏览器设置仅写测试目录。
        var forms = (IDictionary)type.GetField("forms", flags)!.GetValue(window)!;
        var time = DateTimeOffset.Parse("2026-12-31T17:20:00Z");
        forms["雪球登录"] = Create("LoginSessionEditor", client, new WatchLoginStatus(time, time.AddMinutes(10))
            { HttpStatus=429, TimelineHttpStatus=429, TimelineRestrictedUntil=time.AddHours(1) }, token);
        forms["后台采集"] = Create("CollectionFrequencyEditor", client, CollectionFrequency.Default, token);
        forms["原帖浏览器"] = Create("BrowserSettingsEditor", Path.GetFullPath(Path.Combine(directory, Guid.NewGuid()+".txt")));
        var authors = Enumerable.Range(0,1000).Select(i => new Author($"{100000+i}", $"合成作者 {i}")).ToArray();
        Func<Func<Task>,Task> ignore = _ => Task.CompletedTask;
        Action changed = () => throw new Exception("不能写入名单");
        type.GetField("authorEditor", flags)!.SetValue(window, Create("AuthorEditor", window, authors, client, token, ignore, changed));
        var stock = Create("StockVisibilityEditor", client, token, "港股", ignore, changed);
        var rows = (IList)stock.GetType().GetField("rows", flags)!.GetValue(stock)!;
        var rowType = stock.GetType().GetNestedType("StockRow", flags)!;
        for (var i=0;i<50;i++)
            rows.Add(Activator.CreateInstance(rowType, new Security("港股",$"{i:D5}",$"合成标的 {i}","合成行业"),i%2==0));
        type.GetField("stockEditor", flags)!.SetValue(window,stock);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.ShowActivated = false;
        window.Opacity = 0;
        ((Panel)window.Content).Background = window.Background;
        window.Show();
        await window.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        IEnumerable<T> Fields<T>() where T : DependencyObject => WatchEditorChecks.Elements<T>(host);
        var cookie = Fields<PasswordBox>().Single();
        cookie.Password = "synthetic-only";
        var status = Fields<TextBlock>().First().Text;

        if (!status.Contains("2027-01-01 01:20:00") || !status.Contains("01-01 01:30") || !status.Contains("01-01 02:20"))
            throw new Exception("登录和限流时间未转换到北京时间");
        async Task Check(string route, Action verify)
        {
            await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,route,() =>
            {
                if (!host.IsVisible || !host.IsEnabled) throw new Exception(route+" 分类不可用");
                verify();
            });
        }
        await Check("login", () =>
        {
            if (!save.IsVisible || !restore.IsVisible || cookie.SecurePassword.Length == 0 ||
                AutomationProperties.GetName(cookie) != "雪球 Cookie") throw new Exception("登录编辑状态错误");
        });
        Select("原帖浏览器");
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!feedback.Text.Contains("已保存")) throw new Exception(feedback.Text);
        var toggle = Fields<CheckBox>().First();
        toggle.IsChecked = !toggle.IsChecked;
        if (!feedback.Text.Contains("已编辑")) throw new Exception("新草稿沿用上次成功提示");
        Fields<Expander>().Single().IsExpanded=true;
        var selectors=Fields<TextBox>().Single();
        selectors.Text=".synthetic";
        scroll.ScrollToBottom();
        window.UpdateLayout();
        await Check("browser", () => { if (!save.IsVisible || !restore.IsVisible) throw new Exception("浏览器操作不可用"); });
        Select("后台采集");
        var high=Fields<TextBox>().First();
        high.Text="0";
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (feedback.Text.Length==0 || feedback.Text.Contains("已保存")) throw new Exception("无效采集频率未阻止保存");
        restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (high.Text=="0" || !feedback.Text.Contains("默认")) throw new Exception("未恢复默认草稿");
        high.Text="1440";
        if (!feedback.Text.Contains("已编辑")) throw new Exception("更改后仍提示默认值");
        await Check("frequency", () => { if (high.Text!="1440" || !save.IsVisible) throw new Exception("采集草稿丢失"); });
        foreach (var name in new[]{"作者管理","股票显示"})
        {
            Select(name);
            var table=Fields<DataGrid>().Single();
            await Check(name=="作者管理"?"authors":"stocks", () =>
            {
                if (!table.IsVisible || table.ActualHeight<84 || !table.EnableRowVirtualization ||
                    table.Items.Count<20 || table.ItemContainerGenerator.ContainerFromIndex(table.Items.Count-1)!=null)
                    throw new Exception($"{name} 清单或虚拟化异常 {table.ActualHeight} / {table.Items.Count}");
            });
        }
        Select("原帖浏览器");
        if (selectors.Text!=".synthetic") throw new Exception("分类切换丢失草稿");
        window.Close();
        if (cookie.SecurePassword.Length>0) throw new Exception("关闭窗口未清空临时输入");
    }
}
