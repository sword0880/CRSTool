using System.Net;
using System.Text.RegularExpressions;
using CRS.Common.Text;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal static partial class XueqiuStockLinks
{
    private static readonly Uri Home = new("https://xueqiu.com/");

    internal static string ToPlainText(string? html, bool preserveLineBreaks = false)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        return HtmlText.ToPlainText(Links().Replace(html, PreserveStock), preserveLineBreaks);
    }

    private static string PreserveStock(Match link)
    {
        if (!link.Groups["attributes"].Success) return link.Value;
        var href = Attributes().Matches(link.Groups["attributes"].Value)
            .FirstOrDefault(attribute => attribute.Groups["key"].Value.Equals("href", StringComparison.OrdinalIgnoreCase));
        if (href is null || !href.Groups["value"].Success ||
            !Uri.TryCreate(Home, WebUtility.HtmlDecode(href.Groups["value"].Value), out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Host is not ("xueqiu.com" or "www.xueqiu.com") ||
            !uri.AbsolutePath.StartsWith("/S/", StringComparison.OrdinalIgnoreCase)) return link.Value;

        var symbol = uri.AbsolutePath[3..].TrimEnd('/').ToUpperInvariant();
        if (!Symbol().IsMatch(symbol)) return link.Value;
        var name = HtmlText.ToPlainText(link.Groups["label"].Value);
        if (name.Length is < 1 or > 50 || name.Contains('$')) return link.Value;
        var tag = $"${name}({symbol})$";
        return WatchInput.StockTags(tag).Any(x => x.Start == 0 && x.Length == tag.Length)
            ? WebUtility.HtmlEncode(tag) : link.Value;
    }

    [GeneratedRegex("""<!--.*?-->|<(?:script|style)\b[^>]*>.*?(?:</(?:script|style)\s*>|$)|<a\b(?<attributes>(?:[^>"']|"[^"]*"|'[^']*')*)>(?<label>.*?)</a\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Links();

    [GeneratedRegex("""(?:^|\s)(?<key>[a-z_:][a-z0-9_.:-]*)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s"'=<>`]+)))?""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Attributes();

    [GeneratedRegex(@"\A(?:(?:SH|SZ|BJ)[0-9]{6}|HK[0-9]{1,5}|[0-9]{5}|[A-Z]{1,6}(?:[.-][A-Z0-9]{1,3})?)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Symbol();
}
