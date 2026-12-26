using System.IO;
using CRS.Documents.Excel;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed record PortfolioImportRow(int Number, string Symbol, string Group, string Result)
{
    public bool Allowed => Result == "可添加";
    public bool Selected { get; set; } = Result == "可添加";
}

internal static class PortfolioExcelImport
{
    internal static void Template(Stream destination)
    {
        using var writer = new ExcelWriter();
        writer.AddSheet("组合清单", ["组合代码", "组合链接", "分组"], [],
            new(BoldHeader: true, ColumnWidths: [20 * 256, 50 * 256, 22 * 256]));
        writer.AddSheet("填写说明", ["填写说明"], [
            ["第一张表每行一个组合，组合代码、组合链接任选一列填写。"],
            ["代码示例 ZH162137，链接示例 https://xueqiu.com/P/ZH162137。"],
            ["分组可选，留空时使用导入窗口当前选择的分组。重复组合不会改组。"],
            ["请粘贴文本，不使用公式。先导入预览，再核对主理人并确认跟踪。"]
        ], new(BoldHeader: true, ColumnWidths: [96 * 256]));
        writer.Write(destination);
    }

    internal static PortfolioImportRow[] Read(string path, IReadOnlySet<string> existing, string defaultGroup,
        CancellationToken token)
    {
        using var workbook = ExcelReader.Open(path, token);
        var sheet = workbook.SheetNames.FirstOrDefault() ?? throw new ArgumentException("Excel 没有工作表。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<PortfolioImportRow>();
        int code = -1, link = -1, group = -1;
        foreach (var row in workbook.EnumerateRows(sheet, token))
        {
            token.ThrowIfCancellationRequested();
            if (row.Cells.All(cell => string.IsNullOrWhiteSpace(cell.RawText) && cell.Kind is ExcelCellKind.Text or ExcelCellKind.Blank)) continue;
            if (code < 0 && link < 0)
            {
                code = AuthorExcelImport.FindColumn(row.Cells, "组合代码", "雪球组合代码", "组合", "代码", "symbol", "code");
                link = AuthorExcelImport.FindColumn(row.Cells, "组合链接", "雪球组合链接", "链接", "url", "link");
                group = AuthorExcelImport.FindColumn(row.Cells, "分组", "组合分组", "group");
                if (code < 0 && link < 0) throw new ArgumentException("首张工作表需有「组合代码」或「组合链接」表头。");
                continue;
            }
            try
            {
                var value = Text(row.GetCell(code));
                var url = Text(row.GetCell(link));
                var label = Text(row.GetCell(group));
                if (value == "" && url == "" && label == "") continue;
                var symbol = PortfolioCommand.Normalize(value == "" ? url : value);
                if (url != "" && PortfolioCommand.Normalize(url) != symbol)
                    throw new ArgumentException("代码和链接指向不同组合。");
                label = PortfolioCommand.NormalizeGroup(label == "" ? defaultGroup : label);
                var state = existing.Contains(symbol) ? "已存在" : seen.Add(symbol) ? "可添加" : "表内重复";
                output.Add(new(row.Number, symbol, label, state));
            }
            catch (ArgumentException e) { output.Add(new(row.Number, "", "", e.Message)); }
        }
        if (output.Count == 0) throw new ArgumentException("首张工作表中没有可读取的组合。");
        return output.ToArray();
    }

    private static string Text(ExcelCell? cell) => cell switch
    {
        null or { Kind: ExcelCellKind.Blank } => "",
        { Kind: ExcelCellKind.Text } => cell.RawText.Trim(),
        _ => throw new ArgumentException("请使用纯文本，不支持公式、数值或错误单元格。")
    };
}
