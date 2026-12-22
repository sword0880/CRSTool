using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Wpf;
using NPOI.XSSF.UserModel;
using System.IO;

internal static class XueqiuAuthorListChecks
{
    internal static void Run()
    {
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
