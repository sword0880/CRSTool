using System.Text.Json;

namespace CRS.Infrastructure;

/// <summary>列表和同批比较只读资格所需的冻结字段，排除原始快照和逐笔成交。</summary>
internal static class HistoryTrust
{
    // 仅拼接固定列名。SQLite -> 保留 JSON 布尔值和 decimal 原文，避免经 REAL 转换。
    private static readonly string[] Fields =
    [
        "Year", "Broker", "Summary", "CalculationStatus", "DataCompleteness", "ReconciliationStatus",
        "UsageLabel", "Reconciled", "Provisional", "EstimatedTopUpCny", "UnknownGainCount", "ScopeConfirmed",
        "AccountCoverage", "Sources", "CoveredAccounts", "Rates", "CashChecks", "PnlChecks", "Issues",
        "AggregationSources", "TaxInputs", "ForeignCreditAssessment", "CarryEligible", "AccountPeriods"
    ];

    private static readonly string SqliteProjection = "json_object(" +
        string.Join(",", Fields.Select(field => $"'{field}',safe_json -> '$.{field}'")) + ")";
    private static readonly string PostgresProjection = "CAST(json_build_object(" +
        string.Join(",", Fields.Select(field => $"'{field}',CAST(safe_json AS json) -> '{field}'")) + ") AS text)";

    internal static string Projection(DbConnection connection) =>
        connection is NativeSession ? PostgresProjection : SqliteProjection;

    internal static ResultTrust Find(DbConnection connection, DbTransaction tx, string id)
    {
        var json = Dapper.SqlMapper.ExecuteScalar<string>(connection, $"""
            WITH bounded AS (
                SELECT CASE WHEN length(CAST(result_json AS BLOB)) BETWEEN 1 AND @MaxBytes
                    THEN CASE WHEN json_valid(result_json) THEN result_json END END AS safe_json
                FROM calculations WHERE id=@id)
            SELECT CASE WHEN safe_json IS NOT NULL THEN {Projection(connection)} END FROM bounded
            """, new { id, PersistedResultLimits.MaxBytes }, tx);
        return Read(json);
    }

    internal static ResultTrust Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try
        {
            var result = JsonSerializer.Deserialize<CalculationResult>(json, Options);
            return result?.Trust ?? default;
        }
        catch (JsonException) { return default; }
    }

    private static readonly JsonSerializerOptions Options = new() { RespectNullableAnnotations = true };
}
