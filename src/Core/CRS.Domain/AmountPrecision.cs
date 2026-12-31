namespace CRS.Domain;

/// <summary>原币分配和人民币折算共用分位精度。调用方决定何时舍入。</summary>
internal static class AmountPrecision
{
    internal static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
}
