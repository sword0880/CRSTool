using System.Net;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal static class XueqiuLoginCookie
{
    private static readonly string[] LoginNames = ["xq_a_token", "xqat", "xq_id_token", "xq_is_login", "u"];
    private const string InvalidCookie = "请输入已登录雪球账号的单行 Cookie 请求头。";

    internal static string Normalize(string? input)
    {
        if (input is null || input.Length > WatchProtocol.MaximumLoginCookieLength || input.Any(char.IsControl))
            throw new ArgumentException(InvalidCookie);
        var header = input.Trim();
        if (header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) header = header[7..].Trim();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split('=', 2, StringSplitOptions.TrimEntries);
            if (!LoginNames.Contains(parts[0], StringComparer.Ordinal)) continue;
            if (parts.Length != 2 || parts[1].Length == 0 || !parts[1].All(IsCookieValue) || !values.TryAdd(parts[0], parts[1]))
                throw new ArgumentException(InvalidCookie);
        }
        if (!values.ContainsKey("xq_a_token") || values.GetValueOrDefault("xq_is_login") != "1" ||
            values.GetValueOrDefault("u") is not { Length: <= 20 } user || !user.All(char.IsAsciiDigit) || user.All(c => c == '0'))
            throw new ArgumentException(InvalidCookie);
        return string.Join("; ", LoginNames.Where(values.ContainsKey).Select(name => $"{name}={values[name]}"));

        static bool IsCookieValue(char value) => value is '!' or (>= '#' and <= '+') or (>= '-' and <= ':') or
            (>= '<' and <= '[') or (>= ']' and <= '~');
    }

    internal static void AddTo(CookieContainer cookies, Uri address, string normalized)
    {
        foreach (var item in normalized.Split("; ", StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = item.IndexOf('=');
            cookies.Add(address, new Cookie(item[..separator], item[(separator + 1)..], "/") { Secure = true });
        }
    }
}
