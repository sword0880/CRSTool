using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class BrowserSettingsEditor : WatchEditor
{
    internal BrowserSettingsEditor(Window? owner, CancellationToken lifetime, string? settingsPath = null)
        : base(owner, "原帖浏览器设置", 520)
    {
        var settings = PostBrowserSettings.Load(settingsPath);
        var heading = new TextBlock { Text = "页面显示", Margin = new(0, 0, 0, 4) };
        heading.SetResourceReference(StyleProperty, "UiSectionTitle");
        Fields.Children.Add(heading);
        Fields.Children.Add(Hint("设置将在下次打开原帖时生效。", new Thickness(0, 0, 0, 14)));

        var hideNavigation = new CheckBox
        {
            Content = "隐藏雪球网站导航栏",
            FontWeight = FontWeights.SemiBold,
            IsChecked = settings.HideNavigation
        };
        var hideLeftColumn = new CheckBox { Content = "隐藏左侧栏", IsChecked = settings.HideLeftColumn };
        var hideRightColumn = new CheckBox { Content = "隐藏右侧栏", IsChecked = settings.HideRightColumn };
        var hideAiAssistant = new CheckBox
        {
            Content = "隐藏雪球 AI 助手",
            IsChecked = settings.HideAiAssistant,
            Margin = new(0, 10, 0, 0)
        };
        var sideColumns = new UniformGrid { Columns = 2, Margin = new(0, 10, 0, 0) };
        sideColumns.Children.Add(hideLeftColumn);
        sideColumns.Children.Add(hideRightColumn);

        var displayOptions = new StackPanel();
        displayOptions.Children.Add(hideNavigation);
        displayOptions.Children.Add(Hint("同时隐藏导航栏占位，保留原帖正文。", new Thickness(0, 5, 0, 0)));
        displayOptions.Children.Add(sideColumns);
        displayOptions.Children.Add(hideAiAssistant);
        var displayCard = new Border { Child = displayOptions, Margin = new(0, 0, 0, 10) };
        displayCard.SetResourceReference(StyleProperty, "UiSurfaceCard");
        Fields.Children.Add(displayCard);

        var selectors = new TextBox
        {
            Text = string.Join(Environment.NewLine, settings.CustomSelectors),
            AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas"),
            TextAlignment = TextAlignment.Left,
            TextWrapping = TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 122,
            MaxLength = 4000
        };
        AutomationProperties.SetName(selectors, "自定义 CSS 选择器");
        const string selectorHint = "每行一个 CSS 选择器，例如 .sidebar 或 header > nav。";
        AutomationProperties.SetHelpText(selectors, selectorHint);
        var advancedFields = new StackPanel { Margin = new(0, 8, 0, 0) };
        advancedFields.Children.Add(Hint(selectorHint, new Thickness(0, 0, 0, 6)));
        advancedFields.Children.Add(selectors);
        var advanced = new Expander
        {
            Header = "自定义隐藏规则（CSS）",
            Content = advancedFields,
            IsExpanded = settings.CustomSelectors.Length > 0
        };
        var advancedCard = new Border { Child = advanced };
        advancedCard.SetResourceReference(StyleProperty, "UiSurfaceCard");
        Fields.Children.Add(advancedCard);

        var restore = Action("恢复默认", () =>
        {
            var defaults = PostBrowserSettings.Default;
            hideNavigation.IsChecked = defaults.HideNavigation;
            hideLeftColumn.IsChecked = defaults.HideLeftColumn;
            hideRightColumn.IsChecked = defaults.HideRightColumn;
            hideAiAssistant.IsChecked = defaults.HideAiAssistant;
            selectors.Clear();
            advanced.IsExpanded = false;
            ErrorText.Text = "";
        });
        restore.SetResourceReference(StyleProperty, "UiGhostButton");
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new(0, 0, 8, 5), Padding = new(9, 5, 9, 5) };
        var save = AsyncAction("保存", () => WithFeedbackAsync(() =>
        {
            new PostBrowserSettings(
                HideNavigation: hideNavigation.IsChecked == true,
                HideLeftColumn: hideLeftColumn.IsChecked == true,
                HideRightColumn: hideRightColumn.IsChecked == true,
                HideAiAssistant: hideAiAssistant.IsChecked == true,
                CustomSelectors: PostBrowserSettings.ParseCustomSelectors(selectors.Text)).Save(settingsPath);
            CloseAfterSave();
            return Task.CompletedTask;
        }, lifetime));
        save.SetResourceReference(StyleProperty, "UiPrimaryButton");
        Finish(restore, cancel, save);
    }

    private static TextBlock Hint(string text, Thickness margin)
    {
        var hint = new TextBlock { Text = text, Margin = margin };
        hint.SetResourceReference(StyleProperty, "UiHintText");
        return hint;
    }
}
