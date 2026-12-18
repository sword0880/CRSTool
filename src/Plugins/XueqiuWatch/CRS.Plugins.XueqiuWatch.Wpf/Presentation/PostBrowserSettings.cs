using System.IO;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed record PostBrowserSettings(bool HideNavigation, bool HideLeftColumn, bool HideRightColumn, bool HideAiAssistant, string[] CustomSelectors)
{
    private const string NavigationSelector =
        """:is(body > nav, header nav, nav.nav, .nav.stickyFixed, .nav__placeholder):not(:is(main, article, [role="main"]) *)""";
    private const string LeftColumnSelector = "div.user__col--lf";
    private const string RightColumnSelector = "div.home__col--rt";
    private const string AiAssistantSelector = "div.seekball-container";
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRS", "Xueqiu", "hidden-selectors.txt");

    internal static PostBrowserSettings Default => new(HideNavigation: true, HideLeftColumn: false, HideRightColumn: false, HideAiAssistant: false, CustomSelectors: []);

    internal string[] Selectors
    {
        get
        {
            var selectors = new List<string>(CustomSelectors.Length + 4);
            if (HideNavigation) selectors.Add(NavigationSelector);
            if (HideLeftColumn) selectors.Add(LeftColumnSelector);
            if (HideRightColumn) selectors.Add(RightColumnSelector);
            if (HideAiAssistant) selectors.Add(AiAssistantSelector);
            selectors.AddRange(CustomSelectors);
            return selectors.ToArray();
        }
    }

    internal static PostBrowserSettings Load(string? path = null)
    {
        try
        {
            var entries = ParseCustomSelectors(File.ReadAllText(path ?? SettingsPath));
            return new(
                HideNavigation: entries.Contains(NavigationSelector, StringComparer.Ordinal),
                HideLeftColumn: entries.Contains(LeftColumnSelector, StringComparer.Ordinal),
                HideRightColumn: entries.Contains(RightColumnSelector, StringComparer.Ordinal),
                HideAiAssistant: entries.Contains(AiAssistantSelector, StringComparer.Ordinal),
                CustomSelectors: entries.Where(entry => entry is not (NavigationSelector or LeftColumnSelector or RightColumnSelector or AiAssistantSelector)).ToArray());
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return Default;
        }
    }

    internal void Save(string? path = null)
    {
        for (var index = 0; index < CustomSelectors.Length; index++)
        {
            var entry = CustomSelectors[index];
            if (entry.IndexOfAny(['{', '}', ';']) >= 0 || entry.Contains("/*", StringComparison.Ordinal) || entry.Any(char.IsControl))
                throw new ArgumentException($"第 {index + 1} 条自定义规则包含无效字符。每行只填写一个选择器。");
        }

        var destination = Path.GetFullPath(path ?? SettingsPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var staged = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllLines(staged, Selectors);
            File.Move(staged, destination, overwrite: true);
        }
        finally { File.Delete(staged); }
    }

    internal static string[] ParseCustomSelectors(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
