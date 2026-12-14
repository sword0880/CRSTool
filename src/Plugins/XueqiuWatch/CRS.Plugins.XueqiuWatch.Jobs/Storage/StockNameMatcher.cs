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
    private readonly Dictionary<string, Security> unique;

    internal StockNameMatcher(IEnumerable<Security> directory, IEnumerable<Security>? previousNames = null)
    {
        current = directory.ToDictionary(stock => stock.Key, StringComparer.Ordinal);
        var aliases = (previousNames ?? []).Where(stock => current.ContainsKey(stock.Key));
        unique = current.Values.Concat(aliases).GroupBy(stock => Normalize(stock.Name), StringComparer.Ordinal)
            .Select(group => (group.Key, Candidates: group.Select(stock => stock.Key).Distinct(StringComparer.Ordinal).Take(2).ToArray()))
            .Where(group => group.Key.Length >= 3 && group.Candidates.Length == 1)
            .Select(group => (group.Key, Stock: current[group.Candidates[0]]))
            .Where(match => match.Stock.Market is "沪市" or "深市")
            .ToDictionary(match => match.Key, match => match.Stock, StringComparer.Ordinal);
    }

    internal Security WithCurrentName(Security stock) => current.TryGetValue(stock.Key, out var listed)
        ? stock with { Name = listed.Name } : stock;

    internal IEnumerable<(Security Security, int Start, int Length)> Find(string text)
    {
        if (unique.Count == 0) yield break;
        foreach (Match part in NameParts().Matches(text))
        {
            var name = part.Value.Trim();
            if (name.Length is < 3 or > 50 || !unique.TryGetValue(Normalize(name), out var stock)) continue;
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
