using System.Globalization;
using System.IO;
using System.Text;

namespace CRS.Plugins.EquityResearch.Wpf;

internal static partial class ScreeningCsv
{
    public static async Task ExportAsync(ScreeningClient client, RunSummary run, RowFilter filter, int total,
        string path, Action<int> progress, CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var codes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await using (var writer = new StreamWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None),
                new UTF8Encoding(true)))
            {
                var hk = run.RunId.StartsWith("HK-", StringComparison.Ordinal);
                if (hk) await writer.WriteLineAsync("报价日或目录日,规则版本,运行编号,名次,代码,名称,结论,股息率TTM,PE TTM,PB,总市值（港元）,当日成交额（港元）,报价时间（香港）,检查进度,原因");
                else await writer.WriteLineAsync("筛选日,规则版本,运行编号,组合状态,名次,代码,名称,行业,结论,折价,股息率,PE TTM,PB MRQ,派息率,低谷股息率,周期复核,原因");
                while (codes.Count < total)
                {
                    var page = await client.RowsAsync(run.RunId, filter, codes.Count, token);
                    if (page.Total != total) throw new InvalidDataException();
                    foreach (var row in page.Rows)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!codes.Add(row.Code)) throw new InvalidDataException();
                        if (hk)
                        {
                            await writer.WriteLineAsync(string.Join(",", run.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                Cell(run.RuleVersion), Cell(run.RunId), row.Rank?.ToString(CultureInfo.InvariantCulture), Cell(row.Code),
                                Cell(row.Name), Display.Conclusion(row), Ratio(row.DividendYield), row.PeTtm?.ToString(CultureInfo.InvariantCulture),
                                row.PbMrq?.ToString(CultureInfo.InvariantCulture), row.MarketCap?.ToString(CultureInfo.InvariantCulture),
                                row.Turnover?.ToString(CultureInfo.InvariantCulture), Cell(Display.Time(row.Updated)), Cell(new StockView(row).Review), Cell(row.Reason)));
                            continue;
                        }
                        var line = string.Join(",", run.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            Cell(run.RuleVersion), Cell(run.RunId), Cell(run.PreviewReason ?? (run.PortfolioBuilt ? "已建组合" : "仅清单")),
                            row.Rank?.ToString(CultureInfo.InvariantCulture), Cell(row.Code), Cell(row.Name),
                            Cell(Display.Industry(row)), Display.Conclusion(row), Ratio(row.Discount), Ratio(row.DividendYield),
                            row.PeTtm?.ToString(CultureInfo.InvariantCulture), row.PbMrq?.ToString(CultureInfo.InvariantCulture),
                            Ratio(row.Payout), Ratio(row.TroughYield), row.CycleReview ? "是" : "否", Cell(row.Reason));
                        await writer.WriteLineAsync(line);
                    }
                    progress(codes.Count);
                    if (codes.Count < total) await Task.Delay(200, token);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static string? Ratio(decimal? value) => value?.ToString("0.#######%", CultureInfo.InvariantCulture);
    private static string Cell(string? value)
    {
        value ??= "";
        if (value.TrimStart() is [ ('=' or '+' or '-' or '@'), .. ] || value is [ ('\t' or '\r' or '\n'), .. ])
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
