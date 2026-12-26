using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Wpf;
using NPOI.XSSF.UserModel;
using System.IO;

internal static class XueqiuAuthorListChecks
{
    internal static void Run()
    {
        var day = new DateOnly(2026, 1, 1);
        PortfolioNav[] left = [new(day, 1), new(day.AddDays(1), 2), new(day.AddDays(3), 2.4m)];
        PortfolioNav[] right = [new(day.AddDays(1), 1), new(day.AddDays(2), 3), new(day.AddDays(3), 0.95m)];
        if (PortfolioComparison.Align(left, right) is not [{ First: 0, Second: 0 }, { First: 20, Second: -5 }] ||
            PortfolioComparison.Align(left, [right[0]]).Length != 0 ||
            PortfolioComparison.Align(left, [.. right, right[0]]).Length != 0)
            throw new Exception("组合净值对比日期或基准错误。");
        Console.WriteLine("PASS 组合对比按共同观测日计算，拒绝重复日期和不足样本");
        CheckPortfolioImport();
        CheckLargeExcelImport();
        foreach (var size in new[] { 800, 2000, 801, 2101 })
        {
            var authors = Enumerable.Range(1, size).Select(i => new Author($"{i:D8}", $"作者{i:D4}", Active: i % 2 == 0) { Group = i % 4 == 0 ? "测试组" : null }).Reverse().ToArray();
            var rows = AuthorListFilter.Filter(authors, false, "", null, null);
            var pages = AuthorListFilter.PageCount(rows.Length);
            var combined = Enumerable.Range(0, pages).SelectMany(p => AuthorListFilter.Page(rows, p)).ToArray();
            if (combined.Length != size || !combined.SequenceEqual(rows) || AuthorListFilter.Page(rows, pages - 1).Length != (size - 1) % 200 + 1)
                throw new Exception("作者列表分页存在漏项、重复或末页长度不正确。");
            if (AuthorListFilter.Filter(authors, false, " 00000001 ", null, null).Single().Name != "作者0001" ||
                AuthorListFilter.Filter(authors, false, "作者0001", null, null).Single().Account != "00000001" ||
                AuthorListFilter.Filter(authors, false, "", "测试组", true).Length != size / 4 ||
                AuthorListFilter.Filter(authors, false, "", "测试组", false).Length != 0 ||
                AuthorListFilter.Filter(authors, false, "", "", null).Length != size - size / 4)
                throw new Exception("作者搜索或分组/状态组合筛选错误。");
        }
        var archived = new Author("100", "已移出", Active: false, Archived: true);
        if (AuthorListFilter.Filter([archived], false, "", null, null).Length != 0 ||
            AuthorListFilter.Filter([archived], true, "", null, null).Length != 1 || AuthorListFilter.PageCount(0) != 1)
            throw new Exception("作者归档或空列表状态错误。");
        Console.WriteLine("作者名单回归通过：800/801/2000/2101 位分页、搜索、组合筛选、归档与空列表。");
    }

    private static void CheckPortfolioImport()
    {
        foreach (var format in new[] { ".xlsx", ".xls" })
        {
            var path = Path.Combine(Path.GetTempPath(), $"CRS.PortfolioImport-{Guid.NewGuid():N}{format}");
            try
            {
                if (format == ".xlsx")
                {
                    using (var stream = File.Create(path)) PortfolioExcelImport.Template(stream);
                    using var source = File.OpenRead(path);
                    using var template = new XSSFWorkbook(source);
                    if (template.GetSheetAt(0).GetRow(0).GetCell(0).StringCellValue != "组合代码")
                        throw new Exception("导入模板列名错误。");
                }
                using (NPOI.SS.UserModel.IWorkbook book = format == ".xlsx" ? new XSSFWorkbook() : new NPOI.HSSF.UserModel.HSSFWorkbook())
                {
                    var sheet = book.CreateSheet("组合");
                    void Row(int number, params string[] values)
                    {
                        var row = sheet.CreateRow(number);
                        for (var i = 0; i < values.Length; i++) row.CreateCell(i).SetCellValue(values[i]);
                    }
                    Row(0, "组合代码", "组合链接", "分组");
                    Row(1, "zh162137", "", " 红利 ");
                    Row(2, "", "https://xueqiu.com/P/ZH162137");
                    Row(3, "ZH000002");
                    Row(4, "", "https://xueqiu.com/P/ZH000003?abc=1");
                    Row(5, "ZH000004", "https://xueqiu.com/P/ZH162137");
                    Row(6, "", "https://example.org/P/ZH162137");
                    sheet.CreateRow(7).CreateCell(0).SetCellFormula("1+1");
                    using var stream = File.Create(path);
                    book.Write(stream);
                }
                var rows = PortfolioExcelImport.Read(path, new HashSet<string> { "ZH000002" }, "默认", default);
                if (rows.Length != 7 || rows.Count(x => x.Selected) != 2 || rows[0].Group != "红利" ||
                    rows[1].Result != "表内重复" || rows[2].Result != "已存在" ||
                    rows[3] is not { Symbol: "ZH000003", Group: "默认" } || rows.Skip(4).Any(x => x.Allowed))
                    throw new Exception("组合导入校验或分组错误。");
                Console.WriteLine($"PASS 组合 {format} 代码、链接、默认分组、重复、冲突、异域链接及公式");
            }
            finally { File.Delete(path); }
        }
    }

    private static void CheckLargeExcelImport()
    {
        var path = Path.Combine(Path.GetTempPath(), $"CRS.AuthorImport-{Guid.NewGuid():N}.xlsx");
        const int count = 2101;
        try
        {
            using (var workbook = new XSSFWorkbook())
            {
                var sheet = workbook.CreateSheet("authors");
                sheet.CreateRow(0).CreateCell(0).SetCellValue("account");
                for (var i = 1; i <= count; i++)
                    sheet.CreateRow(i).CreateCell(0).SetCellValue((9000000000L + i).ToString());
                sheet.CreateRow(count + 1).CreateCell(0).SetCellValue("9000000001");
                sheet.CreateRow(count + 2).CreateCell(0).SetCellValue("invalid");
                using var stream = File.Create(path);
                workbook.Write(stream);
            }
            var preview = AuthorExcelImport.Read(path, new HashSet<string> { "9000000002" }, CancellationToken.None);
            if (preview.Authors.Length != count - 1 || preview.Duplicates != 2 || preview.InvalidRows != 1 ||
                preview.Authors[^1].Account != (9000000000L + count).ToString())
                throw new Exception("Excel large author preview lost rows or changed deduplication.");
            Console.WriteLine("PASS 2101-row Excel author preview with duplicates and invalid rows.");
        }
        finally { File.Delete(path); }
    }
}
