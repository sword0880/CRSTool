using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public sealed record StockPostRun(string Text, bool IsStock = false, bool IsSelectedStock = false);

internal sealed class StockPostText
{
    private readonly string text;
    private readonly string selectedKey;
    private readonly int previewLength;
    private readonly int previewLines;
    private readonly (Security Security, int Start, int Length)[] tags;

    internal StockPostText(string text, string selectedKey, int previewLength = 360, int previewLines = 6)
    {
        this.text = text.ReplaceLineEndings("\n").Trim();
        this.selectedKey = selectedKey;
        this.previewLength = previewLength;
        this.previewLines = previewLines;
        tags = WatchInput.StockTags(this.text).ToArray();
    }

    internal bool IsLong => text.Length > previewLength || text.Count(c => c == '\n') >= previewLines;

    internal StockPostRun[] FullText() => Format(0, text.Length);

    internal StockPostRun[] Preview()
    {
        if (!IsLong) return FullText();

        var first = Array.Find(tags, tag => tag.Security.Key == selectedKey);
        if (first.Security is null)
        {
            var end = Math.Min(previewLength, text.Length);
            var lines = 0;
            for (var i = 0; i < end; i++)
            {
                if (text[i] != '\n' || ++lines != previewLines) continue;
                end = i;
                break;
            }
            return FormatPreview(0, end, 0, text.Length);
        }

        var lineStart = text.LastIndexOf('\n', first.Start) + 1;
        var lineEnd = text.IndexOf('\n', first.Start);
        if (lineEnd < 0) lineEnd = text.Length;
        if (lineEnd - lineStart <= previewLength) return Format(lineStart, lineEnd);

        var start = Math.Max(lineStart, first.Start - previewLength / 3);
        return FormatPreview(start, Math.Min(lineEnd, start + previewLength), lineStart, lineEnd);
    }

    private StockPostRun[] FormatPreview(int start, int end, int sectionStart, int sectionEnd)
    {
        foreach (var tag in tags)
        {
            var tagEnd = tag.Start + tag.Length;
            if (tag.Start < start && start < tagEnd) start = tag.Start;
            if (tag.Start < end && end < tagEnd) end = tagEnd;
        }
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        if (end < text.Length && char.IsLowSurrogate(text[end])) end++;
        return Format(start, end, start > sectionStart, end < sectionEnd);
    }

    private StockPostRun[] Format(int start, int end, bool cutStart = false, bool cutEnd = false)
    {
        var runs = new List<StockPostRun>();
        if (cutStart) runs.Add(new("…"));
        var position = start;
        foreach (var tag in tags)
        {
            if (tag.Start >= end) break;
            if (tag.Start < start) continue;
            if (position < tag.Start) runs.Add(new(text[position..tag.Start]));
            runs.Add(new(WatchInput.DisplayStockTags(text.Substring(tag.Start, tag.Length)),
                IsStock: true, IsSelectedStock: tag.Security.Key == selectedKey));
            position = tag.Start + tag.Length;
        }
        if (position < end) runs.Add(new(text[position..end]));
        if (cutEnd) runs.Add(new("…"));
        return runs.ToArray();
    }
}
