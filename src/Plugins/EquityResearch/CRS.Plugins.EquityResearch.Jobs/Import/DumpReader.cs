using Parquet;
using Parquet.Schema;
using CRS.Plugins.EquityResearch.Core;

namespace CRS.Plugins.EquityResearch.Jobs.Import;

/// <summary>同花顺全市场文件的一行日线。日期为北京时间。</summary>
internal sealed record DumpBar(string Code, DateOnly Date, decimal Close, decimal Turnover);
/// <summary>同花顺全市场文件的一条公司行动。<see cref="BonusPerShare"/> 是每 1 股送转的股数。</summary>
internal sealed record DumpAction(string Code, DateOnly ExDate, decimal DividendPerShare, decimal BonusPerShare);

internal sealed class DumpFormatException(string message) : InvalidDataException(message);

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
            var count = checked((int)rows.RowCount);
            var codes = await Strings(rows, code, count, token);
            var dates = await Numbers(rows, date, count, token);
            var closes = await Numbers(rows, close, count, token);
            var turnovers = await Numbers(rows, turnover, count, token);
            var adjust = adjusted is null ? null : await Strings(rows, adjusted, count, token);
            var money = currency is null ? null : await Strings(rows, currency, count, token);
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (adjust?[i] is { } a && a != "none") throw new DumpFormatException("日线文件不是未复权价格。");
                if (money?[i] is { } m && m != "CNY") throw new DumpFormatException("日线文件含非人民币价格。");
                if (codes[i] is not { } c || !Stock(c) || dates[i] is not { } ms || closes[i] is not { } px || px <= 0) continue;
                var day = Day(ms);
                if (day < from) continue;
                yield return new(c, day, px, turnovers[i] is { } t && t >= 0 ? t : 0);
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
            var codes = await Strings(rows, code, count, token);
            var dates = await Numbers(rows, date, count, token);
            var cashes = await Numbers(rows, cash, count, token);
            var bonuses = await Numbers(rows, bonus, count, token);
            var money = currency is null ? null : await Strings(rows, currency, count, token);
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

    private static async Task<string?[]> Strings(ParquetRowGroupReader rows, DataField field, int count, CancellationToken token)
    {
        if (field.ClrType != typeof(string)) throw new DumpFormatException($"列 {field.Name} 不是字符串。");
        var values = new string[count];
        await rows.ReadAsync(field, values.AsMemory(), null, token);
        return values;
    }

    private static async Task<decimal?[]> Numbers(ParquetRowGroupReader rows, DataField field, int count, CancellationToken token)
    {
        var result = new decimal?[count];
        if (field.ClrType == typeof(double)) await Read<double>(rows, field, count, result, x => double.IsFinite(x) ? (decimal)x : null, token);
        else if (field.ClrType == typeof(float)) await Read<float>(rows, field, count, result, x => float.IsFinite(x) ? (decimal)x : null, token);
        else if (field.ClrType == typeof(decimal)) await Read<decimal>(rows, field, count, result, x => x, token);
        else if (field.ClrType == typeof(long)) await Read<long>(rows, field, count, result, x => x, token);
        else if (field.ClrType == typeof(int)) await Read<int>(rows, field, count, result, x => x, token);
        else throw new DumpFormatException($"列 {field.Name} 的类型 {field.ClrType.Name} 不是数值。");
        return result;
    }

    private static async Task Read<T>(ParquetRowGroupReader rows, DataField field, int count, decimal?[] result,
        Func<T, decimal?> convert, CancellationToken token) where T : struct
    {
        if (field.IsNullable)
        {
            var values = new T?[count];
            await rows.ReadAsync(field, values.AsMemory(), null, token);
            for (var i = 0; i < count; i++) result[i] = values[i] is { } v ? Safe(convert, v) : null;
        }
        else
        {
            var values = new T[count];
            await rows.ReadAsync(field, values.AsMemory(), null, token);
            for (var i = 0; i < count; i++) result[i] = Safe(convert, values[i]);
        }
    }

    private static decimal? Safe<T>(Func<T, decimal?> convert, T value)
    {
        try { return convert(value); } catch (OverflowException) { return null; }
    }

    internal static CashEvent ToCore(DumpAction action) => new(action.ExDate, action.DividendPerShare, action.BonusPerShare);
}
