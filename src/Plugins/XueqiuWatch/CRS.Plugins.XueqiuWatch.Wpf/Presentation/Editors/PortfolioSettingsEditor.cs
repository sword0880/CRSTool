using System.Windows;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

// 对话框仅校验并返回草稿，管理窗口持有会话和修订号，取消不发请求。
internal sealed class PortfolioSettingsEditor : WatchEditor
{
    public string Symbol { get; private set; } = "";
    public string TargetGroup { get; private set; } = "";
    public bool Pinned { get; private set; }

    internal PortfolioSettingsEditor(Window owner, string title, string[] groups,
        PortfolioHeader? row = null, bool adding = false, string action = "保存") : base(owner, title, 480)
    {
        var code = new TextBox { MaxLength = 512, Text = row?.Symbol ?? "", IsReadOnly = !adding };
        var group = new ComboBox { IsEditable = true, IsTextSearchEnabled = false, ItemsSource = groups, Text = row?.Group ?? "" };
        var pin = new CheckBox { Content = "置顶", IsChecked = row?.Pinned == true, Margin = new(0,10,0,0) };
        if (adding) Field("组合代码或雪球链接", code);
        if (row != null)
        {
            Field("代码", code);
            Field("雪球名称", new TextBox { Text = row.Name, IsReadOnly = true });
            Field("主理人", new TextBox { Text = row.Manager, IsReadOnly = true });
            Field("当前状态", new TextBox { Text = row.State, IsReadOnly = true });
        }
        Field("本地分组（留空表示未分组）", group);
        if (row != null) Fields.Children.Add(pin);
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new(10,5,10,5), Margin = new(0,0,8,5) };
        if (row?.State == "已归档")
        {
            group.IsEnabled = pin.IsEnabled = false;
            cancel.Content = "关闭";
            Finish(cancel);
            return;
        }
        var save = Action(action, () =>
        {
            try
            {
                if (adding) Symbol = PortfolioCommand.Normalize(code.Text);
                TargetGroup = PortfolioCommand.NormalizeGroup(group.Text);
                Pinned = pin.IsChecked == true;
                CloseAfterSave();
            }
            catch (ArgumentException error) { ErrorText.Text = error.Message; }
        });
        save.SetResourceReference(StyleProperty, "UiPrimaryButton");
        save.IsDefault = true;
        Finish(cancel, save);
    }
}
