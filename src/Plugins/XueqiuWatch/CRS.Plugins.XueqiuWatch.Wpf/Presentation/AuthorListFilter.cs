using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal static class AuthorListFilter
{
    internal const int PageSize = 200;
    internal static bool Matches(Author author, string search) =>
        author.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) ||
        author.Account.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static Author[] Filter(IEnumerable<Author> authors, bool archived, string search, string? group, bool? active) =>
        authors.Where(a => a.Archived == archived && Matches(a, search) &&
                (group is null || (a.Group ?? "") == group) && (archived || active is null || a.Active == active))
            .OrderBy(a => a.Name, StringComparer.CurrentCulture).ThenBy(a => a.Account, StringComparer.Ordinal).ToArray();

    internal static int PageCount(int total) => Math.Max(1, (total + PageSize - 1) / PageSize);
    internal static T[] Page<T>(IEnumerable<T> rows, int page) => rows.Skip(page * PageSize).Take(PageSize).ToArray();
}
