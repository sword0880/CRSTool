using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class StockNameMatcher
{
    internal static StockNameMatcher Empty { get; } = new([]);
    private readonly Dictionary<string, Security> current;
    private readonly Lazy<Dictionary<string, Security>> unique;
    internal bool IndexReady => unique.IsValueCreated;

    internal StockNameMatcher(IEnumerable<Security> directory, IEnumerable<Security>? previousNames = null)
    {
        current = directory.ToDictionary(stock => stock.Key, StringComparer.Ordinal);
        // 代码到现名的映射供页面立即使用。先验证目录，只有识别正文才构建简繁和曾用名索引。
        var aliases = (previousNames ?? []).Where(stock => current.ContainsKey(stock.Key)).ToArray();
        foreach (var stock in current.Values.Concat(aliases))
            if (stock.Name is null) throw new InvalidDataException("股票目录缺少名称。");
        unique = new(() => BuildIndex(aliases));
    }

    private Dictionary<string, Security> BuildIndex(Security[] aliases)
    {
        var result = new Dictionary<string, Security>(current.Count, StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in current.Values.Concat(aliases))
        {
            var name = Normalize(candidate.Name);
            if (name.Length < 3 || ambiguous.Contains(name)) continue;
            var listed = current[candidate.Key];
            if (!result.TryAdd(name, listed) && !ReferenceEquals(result[name], listed))
            {
                // 同名不同证券永久排除。港股也参与消歧，避免把 A/H 同名误识别为 A 股。
                result.Remove(name);
                ambiguous.Add(name);
            }
        }
        foreach (var pair in result)
            if (pair.Value.Market is not ("沪市" or "深市")) result.Remove(pair.Key);
        return result;
    }

    internal Security WithCurrentName(Security stock) => current.TryGetValue(stock.Key, out var listed)
        ? stock with { Name = listed.Name } : stock;

    internal IEnumerable<(Security Security, int Start, int Length)> Find(string text)
    {
        if (current.Count == 0 || string.IsNullOrEmpty(text)) yield break;
        var index = unique.Value;
        foreach (Match part in NameParts().Matches(text))
        {
            var name = part.Value.Trim();
            if (name.Length is < 3 or > 50 || !index.TryGetValue(Normalize(name), out var stock)) continue;
            var start = part.Index + part.Value.Length - part.Value.TrimStart().Length;
            yield return (stock, start, name.Length);
        }
    }

    private static string Normalize(string name)
    {
        var normalized = name.Normalize(NormalizationForm.FormKC);
        if (OperatingSystem.IsWindows() && normalized.Length > 0)
        {
            const uint simplifiedChinese = 0x02000000;
            var buffer = new char[normalized.Length];
            var written = LCMapStringEx("zh-CN", simplifiedChinese, normalized, normalized.Length, buffer, buffer.Length, 0, 0, 0);
            if (written == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            normalized = new string(buffer, 0, written);
        }
        return string.Concat(normalized.Where(ch => !char.IsWhiteSpace(ch))).ToUpperInvariant();
    }

    // Use the Windows mapping directly because the Worker can run with .NET invariant globalization.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int LCMapStringEx(string localeName, uint flags, string source, int sourceLength,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] destination,
        int destinationLength, nint version, nint reserved, nint sortHandle);

    [GeneratedRegex(@"[^\r\n、，,；;。！？!?：:]+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NameParts();
}
