using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class BrowserSettingsEditor : WatchEditor
{
    private const string DefaultSelectors =
        """:is(body > nav, header nav, nav.nav, .nav.stickyFixed, .nav__placeholder):not(:is(main, article, [role="main"]) *)""";
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRS", "Xueqiu", "hidden-selectors.txt");

    internal BrowserSettingsEditor(Window? owner, CancellationToken lifetime)
        : base(owner, "原帖浏览器设置", 540)
    {
        var selectors = new TextBox
        {
            Text = string.Join(Environment.NewLine, ReadSelectors()),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 145,
            MaxLength = 4000, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Fields.Children.Add(new TextBlock
        {
            Text = "每行输入一个 HTML 标签或 CSS 选择器，例如 nav、body > header 或 .sidebar。留空会显示所有元素。设置在下次打开原帖时生效。",
            TextWrapping = TextWrapping.Wrap
        });
        Field("隐藏页面元素", selectors);
        Finish(Action("恢复默认", () => selectors.Text = DefaultSelectors),
            AsyncAction("保存", () => WithFeedbackAsync(() =>
            {
                var entries = ParseSelectors(selectors.Text);
                if (entries.Any(entry => entry.IndexOfAny(['{', '}', ';']) >= 0 ||
                    entry.Contains("/*", StringComparison.Ordinal) || entry.Any(char.IsControl)))
                    throw new ArgumentException("请输入 HTML 标签或 CSS 选择器。");

                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                var staged = SettingsPath + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllLines(staged, entries);
                    File.Move(staged, SettingsPath, overwrite: true);
                }
                finally { File.Delete(staged); }
                CloseAfterSave();
                return Task.CompletedTask;
            }, lifetime)), Action("取消", Close));
    }

    internal static string[] ReadSelectors()
    {
        try { return ParseSelectors(File.ReadAllText(SettingsPath)); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [DefaultSelectors];
        }
    }

    private static string[] ParseSelectors(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
