using Parquet;
using Parquet.Schema;
using Parquet.Data;

namespace CRS.Plugins.EquityResearch.Jobs.Import;

/// <summary>同花顺全市场文件的一行日线。日期为北京时间。</summary>
internal sealed record DumpBar(string Code, DateOnly Date, decimal Close, decimal Turnover);
/// <summary>同花顺全市场文件的一条公司行动。<see cref="BonusPerShare"/> 是每 1 股送转的股数。</summary>
internal sealed record DumpAction(string Code, DateOnly ExDate, decimal DividendPerShare, decimal BonusPerShare);

internal sealed class DumpFormatException(string message) : IOException(message);

/// <summary>
/// 按行组流式读取 Parquet。只读取需要的列，内存占用与行组大小相关，与文件总大小无关。
/// 数值列可能是 double、float、decimal、int 或 long，统一转成 decimal；无法表示的值记为缺失。
/// </summary>
internal static class DumpReader
{
    private static readonly TimeZoneInfo Beijing = TimeZoneInfo.CreateCustomTimeZone("Beijing", TimeSpan.FromHours(8), "Beijing", "Beijing");

    /// <summary>读取 daily-k 或 daily-k-10d。from 之前的日期丢弃，只保留沪深代码。</summary>
    public static async IAsyncEnumerable<DumpBar> ReadBarsAsync(Stream file, DateOnly from,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await using var reader = await ParquetReader.CreateAsync(file, leaveStreamOpen: true, cancellationToken: token);
        var code = Field(reader, "thscode");
        var date = Field(reader, "date_ms");
        var close = Field(reader, "close_price");
        var turnover = Field(reader, "turnover");
        var adjusted = Optional(reader, "adjusted");
        var currency = Optional(reader, "currency");
        for (var group = 0; group < reader.RowGroupCount; group++)
        {
            using var rows = reader.OpenRowGroupReader(group);
            // 实际全量文件单组超过 760 万行。先确定保留的下标，再逐列解码、投影和释放。
            var indices = new List<int>();
            var dates = new List<DateOnly>();
            await VisitNumbers(rows, date, (i, ms) =>
            {
                if (ms is null) return;
                var day = Day(ms.Value);
                if (day < from) return;
                indices.Add(i);
                dates.Add(day);
            }, token);
            if (indices.Count == 0) continue;
            // 仅首次十年大行组需要在列之间回收临时解压缓冲，避免独立 Runner 超过 1 GiB。
            void ReleaseLargeColumn()
            {
                if (rows.RowCount >= 2_000_000) GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            }
            ReleaseLargeColumn();
            var codes = await Strings(rows, code, indices, token);
            ReleaseLargeColumn();
            var closes = await Numbers(rows, close, indices, token);
            var turnovers = await Numbers(rows, turnover, indices, token);
            ReleaseLargeColumn();
            var adjust = adjusted is null ? null : await Strings(rows, adjusted, indices, token);
            ReleaseLargeColumn();
            var money = currency is null ? null : await Strings(rows, currency, indices, token);
            ReleaseLargeColumn();
            for (var i = 0; i < indices.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (adjust?[i] is { } a && a != "none") throw new DumpFormatException("日线文件不是未复权价格。");
                if (money?[i] is { } m && m != "CNY") throw new DumpFormatException("日线文件含非人民币价格。");
                if (codes[i] is not { } c || !Stock(c) || closes[i] is not { } px || px <= 0) continue;
                yield return new(c, dates[i], px, turnovers[i] is { } t && t >= 0 ? t : 0);
            }
        }
    }

    /// <summary>读取 adjustment-factors。配股字段只在 Jobs 侧标记，不进入 Core。</summary>
    public static async IAsyncEnumerable<DumpAction> ReadActionsAsync(Stream file,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await using var reader = await ParquetReader.CreateAsync(file, leaveStreamOpen: true, cancellationToken: token);
        var code = Field(reader, "thscode");
        var date = Field(reader, "ex_date_ms");
        var cash = Field(reader, "dividend_per_share");
        var bonus = Field(reader, "per_share_bonus");
        var currency = Optional(reader, "currency");
        for (var group = 0; group < reader.RowGroupCount; group++)
        {
            using var rows = reader.OpenRowGroupReader(group);
            var count = checked((int)rows.RowCount);
            var indices = Enumerable.Range(0, count).ToArray();
            var codes = await Strings(rows, code, indices, token);
            var dates = await Numbers(rows, date, indices, token);
            var cashes = await Numbers(rows, cash, indices, token);
            var bonuses = await Numbers(rows, bonus, indices, token);
            var money = currency is null ? null : await Strings(rows, currency, indices, token);
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (money?[i] is { } m && m != "CNY") throw new DumpFormatException("公司行动文件含非人民币金额。");
                if (codes[i] is not { } c || !Stock(c) || dates[i] is not { } ms) continue;
                var dividend = cashes[i] is { } d && d > 0 ? d : 0;
                var shares = bonuses[i] is { } b && b > 0 ? b : 0;
                if (dividend == 0 && shares == 0) continue;
                yield return new(c, Day(ms), dividend, shares);
            }
        }
    }

    /// <summary>列名、Parquet 类型和行组数，供 P0 记录文件结构。</summary>
    public static async Task<(string Name, string Type, bool Nullable)[]> DescribeAsync(Stream file, CancellationToken token)
    {
        await using var reader = await ParquetReader.CreateAsync(file, leaveStreamOpen: true, cancellationToken: token);
        return reader.Schema.GetDataFields().Select(f => (f.Name, f.ClrType.Name, f.IsNullable)).ToArray();
    }

    internal static DateOnly Day(decimal milliseconds) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds), Beijing).DateTime);

    private static bool Stock(string code) => code.Length == 9 && code[..6].All(char.IsAsciiDigit) && code[6..] is ".SH" or ".SZ";

    private static DataField Field(ParquetReader reader, string name) =>
        Optional(reader, name) ?? throw new DumpFormatException($"文件缺少必需列 {name}。");

    private static DataField? Optional(ParquetReader reader, string name) =>
        reader.Schema.GetDataFields().FirstOrDefault(f => f.Name == name);

    private static async Task<string?[]> Strings(ParquetRowGroupReader rows, DataField field, IReadOnlyList<int> indices, CancellationToken token)
    {
        using var raw = await rows.ReadRawColumnDataBaseAsync(field, token);
        if (raw is not RawColumnData<ReadOnlyMemory<char>> values)
            throw new DumpFormatException($"列 {field.Name} 不是字符串。");
        var result = new string?[indices.Count];
        var next = 0;
        Visit(values, rows, field, (i, text) =>
        {
            if (next < indices.Count && indices[next] == i) result[next++] = text?.ToString();
        }, token);
        return result;
    }

    private static async Task<decimal?[]> Numbers(ParquetRowGroupReader rows, DataField field, IReadOnlyList<int> indices, CancellationToken token)
    {
        var result = new decimal?[indices.Count];
        var next = 0;
        await VisitNumbers(rows, field, (i, value) =>
        {
            if (next < indices.Count && indices[next] == i) result[next++] = value;
        }, token);
        return result;
    }

    private static async Task VisitNumbers(ParquetRowGroupReader rows, DataField field, Action<int, decimal?> accept, CancellationToken token)
    {
        using var raw = await rows.ReadRawColumnDataBaseAsync(field, token);
        switch (raw)
        {
            case RawColumnData<double> column: Read(column, x => double.IsFinite(x) ? (decimal)x : null); break;
            case RawColumnData<float> column: Read(column, x => float.IsFinite(x) ? (decimal)x : null); break;
            case RawColumnData<decimal> column: Read(column, x => x); break;
            case RawColumnData<long> column: Read(column, x => x); break;
            case RawColumnData<int> column: Read(column, x => x); break;
            default: throw new DumpFormatException($"列 {field.Name} 的类型 {field.ClrType.Name} 不是数值。");
        }

        void Read<T>(RawColumnData<T> column, Func<T, decimal?> convert) where T : struct =>
            Visit(column, rows, field, (i, value) =>
            {
                decimal? number = null;
                try { if (value is { } v) number = convert(v); }
                catch (OverflowException) { /* 不可表示的值按缺失处理。 */ }
                accept(i, number);
            }, token);
    }

    // Parquet 可空列只紧凑存放非空值。按定义级别恢复行号，不展开整列可空对象。
    private static void Visit<T>(RawColumnData<T> raw, ParquetRowGroupReader rows, DataField field,
        Action<int, T?> accept, CancellationToken token) where T : struct
    {
        var values = raw.Values;
        var levels = field.IsNullable ? raw.DefinitionLevels : default;
        var count = checked((int)rows.RowCount);
        var index = 0;
        for (var i = 0; i < count; i++)
        {
            if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
            accept(i, !field.IsNullable || levels[i] != 0 ? values[index++] : null);
        }
    }
}
