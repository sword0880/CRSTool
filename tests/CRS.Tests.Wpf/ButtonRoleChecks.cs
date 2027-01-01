using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CRS.DesktopClient.Styles;
using UiButton = Wpf.Ui.Controls.Button;
using static DatePickerStyleChecks;

internal static class ButtonRoleChecks
{
    public class OfflineWorkspace : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_CanManage" ? true : throw new InvalidOperationException("离线测试禁止访问后台");
    }

    internal static async Task RunAsync(string path, string directory)
    {
        Directory.CreateDirectory(directory);
        var app = Application.Current;
        var contrast = new HighContrastPalette();
        app.Resources.MergedDictionaries.Add(contrast);
        var window = new Window { Width=1040,Height=640,ShowActivated=false,ShowInTaskbar=false,Opacity=0 };
        Color ColorOf(Brush brush) => ((SolidColorBrush)brush).Color;
        Color Resource(string name) => ColorOf((Brush)window.FindResource(name));
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(Resource("BrandWorkspaceActionBrush"), Wpf.Ui.Appearance.ApplicationTheme.Light);
        var panel = new WrapPanel { Background=Brushes.White };
        window.Content = panel;
        Button Native(string key) => new() { Content=key,Style=(Style)window.FindResource(key) };
        var primary = new Button[] { Native("PrimaryAction"), Native("UiPrimaryButton"), Native("UiFinanceAction"),
            new UiButton { Content="常规保存", Appearance=Wpf.Ui.Controls.ControlAppearance.Primary },
            new UiButton { Content="工作区保存", Appearance=Wpf.Ui.Controls.ControlAppearance.Primary,
                Style=(Style)window.FindResource("UiFinancePrimaryControl") } };
        var danger = Native("UiDangerButton");
        var secondary = Native("UiSecondaryButton");
        foreach(var button in primary.Append(secondary).Append(danger)) panel.Children.Add(button);
        window.Show();
        window.UpdateLayout();
        void VerifyPrimary(Button b)
        {
            if (ColorOf(b.Background)!=Resource("BrandWorkspaceActionBrush") || ColorOf(b.Foreground)!=Resource("BrandOnAccentBrush"))
                throw new Exception($"{b.Content} 主操作颜色不一致 {b.Background} / {b.Foreground}");
        }
        foreach (var b in primary)
        {
            VerifyPrimary(b);
            SetState(b,typeof(UIElement),UIElement.IsMouseOverProperty,true);
            window.UpdateLayout();
            if (ColorOf(b.Background)!=Resource("BrandWorkspacePressedBrush")) throw new Exception($"{b.Content} 悬停 {b.Background}");
            SetState(b,typeof(ButtonBase),ButtonBase.IsPressedProperty,true);
            window.UpdateLayout();
            if (ColorOf(b.Background)!=Resource("BrandWorkspacePressedBrush")) throw new Exception($"{b.Content} 按下 {b.Background}");
            SetState(b,typeof(ButtonBase),ButtonBase.IsPressedProperty,false);
            SetState(b,typeof(UIElement),UIElement.IsMouseOverProperty,false);
            SetState(b,typeof(UIElement),UIElement.IsKeyboardFocusedProperty,true);
            window.UpdateLayout();
            var border = b.Template.FindName("ButtonBorder",b) as Border;
            if (ColorOf(border?.BorderBrush ?? b.BorderBrush)!=Resource("BrandTextPrimaryBrush"))
                throw new Exception($"{b.Content} 缺少键盘焦点指示");
            SetState(b,typeof(UIElement),UIElement.IsKeyboardFocusedProperty,false);
            b.IsEnabled=false;
            if (ColorOf(b.Background)==Resource("BrandWorkspaceActionBrush")) throw new Exception($"{b.Content} 禁用色");
            b.IsEnabled=true;
        }
        if (ColorOf(danger.Foreground)!=Resource("BrandStatusErrorBrush") || ColorOf(secondary.Background)!=Resource("BrandSurfaceAltBrush"))
            throw new Exception("中性和危险操作未分色");
        contrast.Apply(true);
        window.UpdateLayout();
        foreach (var b in primary) VerifyPrimary(b);
        contrast.Apply(false);
        window.UpdateLayout();
        foreach (var b in primary) VerifyPrimary(b);
        Console.WriteLine("PASS 主操作、悬停、按下、禁用、危险、中性、高对比资源切换");

        var plugin = Assembly.LoadFrom(Path.GetFullPath(path));
        var core = Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(plugin.Location)!, "CRS.Plugins.NationalTeam.Core.dll"));
        var contract = core.GetType("CRS.Plugins.NationalTeamWatch.Application.INationalTeamWorkspace",true)!;
        var workspace = DispatchProxy.Create(contract,typeof(OfflineWorkspace));
        Type View(string name) => plugin.GetType("CRS.Plugins.NationalTeamWatch.Presentation."+name,true)!;
        var model = Activator.CreateInstance(View("EtfViewModel"),workspace,new CancellationToken(true));
        var page = (UserControl)Activator.CreateInstance(View("EtfPage"),model,false)!;
        page.Background = (Brush)window.FindResource("BrandCanvasBrush");
        window.Content = page;
        await window.Dispatcher.InvokeAsync(()=>{}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var toolbar = (WrapPanel)page.FindName("EtfQueryToolbar");
        var actions = toolbar.Children.OfType<UiButton>().ToArray();
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,"etf",() =>
        {
            if (!toolbar.IsVisible || actions.Length!=3 || !actions[0].IsEnabled || !actions[1].IsEnabled || actions[2].IsEnabled)
                throw new Exception("ETF 工具栏权限或忙碌状态异常");
            VerifyPrimary(actions[0]);
            if (ColorOf(actions[1].Background)==Resource("BrandWorkspaceActionBrush")) throw new Exception("刷新抢占主操作");
        });
        var configuration = (TabItem)page.FindName("ConfigurationTab");
        configuration.IsSelected=true;
        window.UpdateLayout();
        var save=(UiButton)page.FindName("SaveEtfConfiguration");
        save.BringIntoView();
        await window.Dispatcher.InvokeAsync(()=>{}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (!save.IsVisible || actions[0].Appearance==Wpf.Ui.Controls.ControlAppearance.Primary)
            throw new Exception("配置页主操作冲突");
        VerifyPrimary(save);
        WorkspaceWindowChecks.Capture(window,Path.Combine(directory,"etf-configuration.png"));
        ((TabControl)configuration.Parent).SelectedIndex=0;
        window.UpdateLayout();
        VerifyPrimary(actions[0]);
        window.Close();
    }
}
