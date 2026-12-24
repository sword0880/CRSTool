using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class CollectionFrequencyEditor : WatchEditor
{
    internal CollectionFrequencyEditor(Window? owner, WorkerWatchClient client, CollectionFrequency settings,
        CancellationToken lifetime) : base(owner, "后台采集设置", 460)
    {
        var hint = new TextBlock
        {
            Text = "可配置作者采集频率，以及新增作者首次加入观察名单时向前回补的历史天数。实际采集时间仍受请求额度、任务状态和接口退避影响。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 0, 0, 10)
        };
        hint.SetResourceReference(StyleProperty, "UiHintText");
        Fields.Children.Add(hint);
        var intervals = new Grid();
        intervals.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        intervals.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        intervals.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Fields.Children.Add(intervals);
        var high = AddInterval(intervals, "重点采集", settings.HighMinutes);
        var normal = AddInterval(intervals, "普通采集", settings.NormalMinutes);
        var low = AddInterval(intervals, "低活跃采集", settings.LowMinutes);
        var continuation = AddInterval(intervals, "续采及到期复查", settings.ContinueMinutes);
        var historyDays = AddInterval(intervals, "新作者历史回补范围", settings.NewAuthorHistoryDays, "天");
        var limits = new TextBlock
        {
            Text = "采集间隔 5–1440 分钟；续采 5–60 分钟，且不得大于重点间隔。新作者历史回补范围 1–365 天。后台任务需处于启用或已提交状态。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 12, 0, 0)
        };
        limits.SetResourceReference(StyleProperty, "UiHintText");
        Fields.Children.Add(limits);

        var restore = Action("恢复默认", () =>
        {
            var defaults = CollectionFrequency.Default;
            high.Text = defaults.HighMinutes.ToString(CultureInfo.InvariantCulture);
            normal.Text = defaults.NormalMinutes.ToString(CultureInfo.InvariantCulture);
            low.Text = defaults.LowMinutes.ToString(CultureInfo.InvariantCulture);
            continuation.Text = defaults.ContinueMinutes.ToString(CultureInfo.InvariantCulture);
            historyDays.Text = defaults.NewAuthorHistoryDays.ToString(CultureInfo.InvariantCulture);
            ErrorText.Text = "";
        });
        restore.SetResourceReference(StyleProperty, "UiGhostButton");
        var save = AsyncAction("保存", () => WithFeedbackAsync(async () =>
        {
            var draft = new CollectionFrequency(Read(high), Read(normal), Read(low), Read(continuation), settings.Revision)
            {
                NewAuthorHistoryDays = Read(historyDays)
            };
            draft.Validate();
            await client.SaveAsync(new("collection-frequency-save") { Frequency = draft }, lifetime);
            CloseAfterSave();
        }, lifetime));
        save.SetResourceReference(StyleProperty, "UiPrimaryButton");
        Finish(restore, Action("取消", Close), save);
    }

    private static TextBox AddInterval(Grid grid, string label, int minutes, string unitText = "分钟")
    {
        var row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var box = new TextBox { Text = minutes.ToString(CultureInfo.InvariantCulture), MaxLength = 4,
            Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Margin = new(0, 5, 0, 5) };
        AutomationProperties.SetName(box, $"{label}（{unitText}）");
        var caption = new Label { Content = label, Target = box, VerticalAlignment = VerticalAlignment.Center, Padding = new(0) };
        var unit = new TextBlock { Text = unitText, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 0, 0) };
        unit.SetResourceReference(StyleProperty, "UiHintText");
        Grid.SetRow(caption, row);
        Grid.SetRow(box, row);
        Grid.SetColumn(box, 1);
        Grid.SetRow(unit, row);
        Grid.SetColumn(unit, 2);
        grid.Children.Add(caption);
        grid.Children.Add(box);
        grid.Children.Add(unit);
        return box;
    }

    private static int Read(TextBox input) => int.TryParse(input.Text.Trim(), NumberStyles.None,
        CultureInfo.InvariantCulture, out var minutes) ? minutes : throw new ArgumentException("请输入有效的整数分钟数。");
}
