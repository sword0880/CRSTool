using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Wpf;

internal static class XueqiuAuthorListChecks
{
    internal static void Run()
    {
        foreach (var size in new[] { 800, 2000, 801 })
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
        Console.WriteLine("作者名单回归通过：800/801/2000 位分页、搜索、组合筛选、归档与空列表。");
    }
}
