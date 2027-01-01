using CRS.Documents.Excel;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed record AuthorExcelPreview(string Sheet,Author[] Authors,int Duplicates,int InvalidRows,string[] Issues, string[] UnnamedAccounts);

internal static class AuthorExcelImport
{
    public static AuthorExcelPreview Read(string path,IReadOnlySet<string> existing,CancellationToken token)
    {
        using var workbook=ExcelReader.Open(path,token);
        var sheet=workbook.SheetNames.FirstOrDefault()??throw new ArgumentException("Excel 文件没有工作表。");
        using var rows=workbook.EnumerateRows(sheet,token).GetEnumerator();
        while(rows.MoveNext())
        {
            if(rows.Current.Cells.Any(cell=>!string.IsNullOrWhiteSpace(cell.RawText)))
                return ReadData(sheet,rows,existing,token);
        }
        throw new ArgumentException("首个工作表为空，请填写表头和作者资料。");
    }

    private static AuthorExcelPreview ReadData(string sheet,IEnumerator<ExcelRow> rows,IReadOnlySet<string> existing,CancellationToken token)
    {
        var header=rows.Current.Cells;
        var accountColumn=FindColumn(header,"ID","雪球账号ID","雪球账号","账号ID","账号","主页链接","雪球主页链接","account");
        if(accountColumn<0)throw new ArgumentException("首个工作表的表头需要有「雪球账号 ID」或「主页链接」一列。");
        var nameColumn=FindColumn(header,"显示名称","作者名称","作者","昵称","名称","name");
        var groupColumn=FindColumn(header,"分组","group");
        var noteColumn=FindColumn(header,"备注","note");
        var seen=new HashSet<string>(existing,StringComparer.Ordinal);
        var authors=new List<Author>();
        // 明确记录缺名行，禁止按“名称恰好等于 ID”猜测是否为自动占位。
        var unnamed=new List<string>();
        var issues=new List<string>();
        var duplicates=0;
        var invalid=0;
        while(rows.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            var row=rows.Current;
            var account=row.GetCell(accountColumn);
            var name=row.GetCell(nameColumn);
            var group=row.GetCell(groupColumn);
            var note=row.GetCell(noteColumn);
            if(new[]{account,name,group,note}.All(cell=>cell is null ||
                cell.Kind is ExcelCellKind.Blank || cell.Kind is ExcelCellKind.Text && string.IsNullOrWhiteSpace(cell.RawText)))continue;
            try
            {
                var accountText=ReadText(account,allowNumber:true);
                if(account?.Kind==ExcelCellKind.Number && accountText.Length>15)
                    throw new ArgumentException("超过 15 位的数字账号须以文本保存，避免 Excel 丢失精度。");
                var id=WatchInput.AccountId(accountText);
                if(seen.Contains(id)){duplicates++;continue;}
                var display=WatchInput.Text(ReadText(name),40);
                var author=new Author(id,display.Length==0?id:display,WatchInput.Text(ReadText(note),80))
                    {Group=WatchInput.Text(ReadText(group),WatchProtocol.AuthorGroupMaxLength),AwaitingNickname=display.Length==0};
                seen.Add(id);
                authors.Add(author);
                if(display.Length==0) unnamed.Add(id);
            }
            catch(ArgumentException error)
            {
                invalid++;
                if(issues.Count<8)issues.Add($"第 {row.Number} 行：{error.Message}");
            }
        }
        return new(sheet,authors.ToArray(),duplicates,invalid,issues.ToArray(),unnamed.ToArray());
    }

    internal static int FindColumn(IReadOnlyList<ExcelCell> header,params string[] aliases)
    {
        var matches=header.Where(cell=>cell.Kind==ExcelCellKind.Text &&
            aliases.Contains(cell.RawText.Trim().Replace(" ","",StringComparison.Ordinal),StringComparer.OrdinalIgnoreCase)).ToArray();
        if(matches.Length>1)throw new ArgumentException($"表头有多列可对应「{aliases[0]}」，请只保留一列。");
        return matches is [{ColumnIndex:var column}]?column:-1;
    }

    private static string ReadText(ExcelCell? cell,bool allowNumber=false) => cell switch
    {
        null or {Kind:ExcelCellKind.Blank}=>"",
        {Kind:ExcelCellKind.Text}=>cell.RawText.Trim(),
        {Kind:ExcelCellKind.Number} when allowNumber=>cell.RawText.Trim(),
        _=>throw new ArgumentException("请使用文本或直接填写账号 ID，导入不使用公式或错误值。")
    };
}
