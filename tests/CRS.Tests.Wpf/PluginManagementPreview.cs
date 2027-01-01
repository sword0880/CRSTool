using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CRS.DesktopClient.Views.Pages;
using CRS.PluginHost;

internal static class PluginManagementPreview
{
    public static void Run(string directory)
    {
        Exception? failure=null;
        var thread=new Thread(()=>
        {
            try
            {
                var app=new System.Windows.Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary{Theme=Wpf.Ui.Appearance.ApplicationTheme.Light});
                app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
                app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/BrandPalette.xaml")});
                app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/SharedStyles.xaml")});
                var statuses=Enumerable.Range(0,80).Select(n=>new PluginStatus($"test.plugin.{n:000}",$"插件名称 {n:000}")).ToArray();
                var saves=new List<string>();
                Directory.CreateDirectory(directory);
                foreach(var width in new[]{1040,1280,1440})
                {
                    var page=new PluginManagementPage(statuses,(id,enabled)=>saves.Add(id+":"+enabled),_=>true);
                    var root=new Border{Background=(Brush)app.FindResource("BrandCanvasBrush"),Child=page};
                    root.Measure(new Size(width,740));root.Arrange(new Rect(0,0,width,740));root.UpdateLayout();
                    var grid=page.FindName("PluginTable") as DataGrid
                        ??throw new InvalidOperationException("插件管理缺少可操作的真实 DataGrid");
                    if(grid.Items.Count!=80 || grid.Columns.Count!=5 || !grid.IsReadOnly || grid.CanUserSortColumns ||
                        !grid.EnableRowVirtualization || grid.SelectionUnit!=DataGridSelectionUnit.FullRow)
                        throw new InvalidOperationException("插件管理表格失去只读/禁排序/虚拟化/整行选择契约");
                    if(!VirtualizingPanel.GetIsVirtualizing(grid) || VirtualizingPanel.GetVirtualizationMode(grid)!=VirtualizationMode.Recycling)
                        throw new InvalidOperationException("插件表格行回收虚拟化未生效");
                    grid.SelectedIndex=0;
                    if(grid.SelectedItem!=page.Rows[0])throw new InvalidOperationException("插件管理表格失去行选择交互");
                    if(width==1040)
                    {
                        page.Rows[0].ToggleCommand.Execute(null);
                        if(page.Rows[0].IsNextEnabled || saves.Count!=1 || !saves[0].EndsWith(":False",StringComparison.Ordinal))
                            throw new InvalidOperationException("插件启动选项未透传到原保存回调");
                    }
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    root.UpdateLayout();
                    var bitmap=new RenderTargetBitmap(width,740,96,96,PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var output=File.Create(Path.Combine(directory,$"plugin-management-{width}.png"));
                    encoder.Save(output);
                    var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
                    var sample = row.TranslatePoint(new Point(row.ActualWidth / 2, row.ActualHeight - 5), root);
                    var pixel = new byte[4];
                    bitmap.CopyPixels(new Int32Rect((int)sample.X, (int)sample.Y, 1, 1), pixel, 4, 0);
                    var selection = ((SolidColorBrush)app.FindResource("BrandPressedSurfaceBrush")).Color;
                    var actual = Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
                    if (actual != selection)
                        throw new InvalidOperationException($"插件选中行底色为 {actual}，应为 {selection}。行选中状态：{row.IsSelected}，行背景：{row.Background}。");
                    var rows=Enumerable.Range(0,80).Select(i=>new PluginCatalogRow(
                        new(DesktopPluginChannel.Xueqiu with {Name=$"合成插件 {i}"+(i==0?new string('长',40):"")},
                            new(new Version(2,0,1),"tag","file",1,""),new Version(1,0,50),new Version(2,0,67)),
                        i%2==0?"等待兼容的 Worker 版本":"可安装","安装",i%2==1)).ToArray();
                    page.SetCatalog(()=>Task.FromResult<IReadOnlyList<PluginCatalogRow>>(rows),
                        _=>throw new Exception("预览中不应安装插件"));
                    ((TabControl)page.FindName("PluginTabs")).SelectedIndex=1;
                    root.Measure(new Size(width,740));root.Arrange(new Rect(0,0,width,740));root.UpdateLayout();
                    var catalog=(DataGrid)page.FindName("CatalogEntries");
                    if(catalog.Items.Count!=80 || catalog.Columns.Count!=5 || !catalog.IsReadOnly ||
                        catalog.RowHeight!=grid.RowHeight || catalog.CellStyle!=grid.CellStyle ||
                        catalog.RowStyle!=grid.RowStyle || catalog.ColumnHeaderStyle!=grid.ColumnHeaderStyle ||
                        catalog.CanUserSortColumns || !catalog.EnableRowVirtualization)
                        throw new Exception("GitHub 目录与已安装表格的交互或主题不一致");
                    root.Dispatcher.Invoke(()=>{}, DispatcherPriority.ApplicationIdle);
                    catalog.SelectedIndex=1;
                    root.UpdateLayout();
                    var shot=new RenderTargetBitmap(width,740,96,96,PixelFormats.Pbgra32);
                    shot.Render(root);
                    var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(shot));
                    using var file=File.Create(Path.Combine(directory,$"github-plugins-{width}.png"));
                    png.Save(file);
                    // 以真实窗口检查禁用原因和操作名称，不执行安装。
                    var catalogHost = new Window { Width=width, Height=700, WindowStyle=WindowStyle.None, ResizeMode=ResizeMode.NoResize, Content=root, ShowActivated=false, ShowInTaskbar=false };
                    try
                    {
                        catalogHost.Show();
                        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                        catalogHost.UpdateLayout();
                        for (int i = 0; i < 2; i++)
                        {
                            var presenter = (ContentPresenter)catalog.Columns[4].GetCellContent(rows[i]);
                            presenter.ApplyTemplate();
                            var action = (Button)VisualTreeHelper.GetChild(presenter, 0);
                            if (action.IsEnabled != rows[i].CanAct || !ToolTipService.GetShowOnDisabled(action) ||
                                !Equals(action.ToolTip, rows[i].State) ||
                                System.Windows.Automation.AutomationProperties.GetName(action) != $"{rows[i].Action} {rows[i].Title}")
                                throw new Exception("插件操作权限、禁用原因或可访问名称不符");
                        }
                        WorkspaceWindowChecks.Capture(catalogHost, Path.Combine(directory, $"catalog-window-{width}.png"));
                        catalog.ScrollIntoView(rows[^1]);root.UpdateLayout();
                    }
                    finally { catalogHost.Close(); }
                    if(catalog.ItemContainerGenerator.ContainerFromIndex(79) is not DataGridRow)
                        throw new Exception("GitHub 目录无法滚动到最后一行");
                }
                var live = new PluginStatus("test.live", "热更新插件") { Version = "1.0.0", State = PluginState.Started };
                var notice = "1.0.1 等待应用";
                var livePage = new PluginManagementPage([live], (_, _) => {}, _ => true,
                    updatePlugin: _ => Task.FromResult(notice), updateAction: _ => "应用更新", readUpdateNotice: _ => notice);
                var liveGrid = (DataGrid)livePage.FindName("PluginTable");
                var noticeBlock = (TextBlock)livePage.FindName("PluginUpdateNotice");
                // Use an actual connected presentation source; setting SelectedIndex before
                // WPF binding/TabControl realization can leave SelectedItem null.
                var host = new Window { Width=1280, Height=740, Content=livePage, ShowActivated=false, ShowInTaskbar=false,
                    WindowStartupLocation=WindowStartupLocation.Manual, Left=-12000, Top=-12000 };
                try
                {
                    host.Show();
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    host.UpdateLayout();
                    if (!livePage.IsLoaded || liveGrid.Items.Count != 1 || liveGrid.SelectedItem != livePage.Rows[0] ||
                        noticeBlock.Text != notice)
                        throw new InvalidOperationException($"管理页首次加载状态不正确：Loaded={livePage.IsLoaded}, Items={liveGrid.Items.Count}, Selected={liveGrid.SelectedIndex}, Notice={noticeBlock.Text}");
                    var rowNotifications = new List<string?>();
                    var overviewNotifications = new List<string?>();
                    livePage.Rows[0].PropertyChanged += (_, e) => rowNotifications.Add(e.PropertyName);
                    livePage.PropertyChanged += (_, e) => overviewNotifications.Add(e.PropertyName);
                    live.Version = "1.0.1";
                    live.State = PluginState.Failed;
                    live.RecoveryMessage = "需重启恢复";
                    notice = "最近更新：1.0.1 · 已回滚 · 需重启 WPF";
                    // Let the actual 5-second dispatcher timer refresh the loaded page.
                    // A bounded dispatcher frame avoids a synthetic Loaded event or private method invocation.
                    var frame = new DispatcherFrame();
                    var deadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
                    deadline.Tick += (_, _) => { deadline.Stop(); frame.Continue = false; };
                    deadline.Start();
                    try { Dispatcher.PushFrame(frame); }
                    finally { deadline.Stop(); }
                    if (livePage.Rows[0].Version != "1.0.1" || livePage.Running != 0 || livePage.Failed != 1 ||
                        !rowNotifications.Contains(nameof(PluginManagementRow.Version)) ||
                        !overviewNotifications.Contains(nameof(PluginManagementPage.Failed)) ||
                        noticeBlock.Text != notice)
                        throw new InvalidOperationException($"热更新后管理页未同步：Version={livePage.Rows[0].Version}, Running={livePage.Running}, Failed={livePage.Failed}, RowNotifications={string.Join(",",rowNotifications)}, OverviewNotifications={string.Join(",",overviewNotifications)}, Selected={liveGrid.SelectedIndex}, Notice={noticeBlock.Text}");
                    host.Content = null;
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    if (livePage.IsLoaded)
                        throw new InvalidOperationException("插件管理页面离开导航后仍处于 Loaded 状态。");
                }
                finally { host.Content = null; host.Close(); }
                Console.WriteLine("PASS 插件管理：80行合成状态、三种宽度截图、热更新运行状态与恢复记录同步");
            }
            catch(Exception error){failure=error;}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();thread.Join();
        if(failure is not null)throw failure;
    }
}
