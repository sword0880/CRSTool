using System.Globalization;
using System.Text.Json;
using CRS.Plugins.EquityResearch.Core;
using Microsoft.Data.Sqlite;

namespace CRS.Plugins.EquityResearch.Jobs.Storage;

internal sealed partial class ResearchStore
{
    private string? LatestPortfolio(bool hongKong, SqliteTransaction? transaction = null) =>
        Scalar("""
            SELECT run_id FROM screening_run WHERE portfolio_built=1 AND (run_id LIKE 'HK-%')=$hk
            ORDER BY as_of DESC,created_utc DESC,run_id DESC LIMIT 1
            """, transaction, ("$hk", hongKong ? 1 : 0)) as string;

    public ShadowPortfolio? ReadPortfolio(string? runId = null, bool hongKong = false)
    {
        runId ??= LatestPortfolio(hongKong);
        if (runId is null || runId.StartsWith("HK-", StringComparison.Ordinal) != hongKong ||
            Scalar("SELECT as_of FROM screening_run WHERE portfolio_built=1 AND run_id=$id",
            null, ("$id",runId)) is not string date) return null;
        using var command = Command("""
            SELECT s.row,e.reason,e.evidence,e.recorded_utc FROM screening_row s
            LEFT JOIN holding_exit e ON s.run_id=e.run_id AND s.code=e.code
            WHERE s.run_id=$id AND s.in_portfolio=1 ORDER BY s.rank,s.code
            """, null, ("$id",runId));
        using var reader = command.ExecuteReader();
        var holdings = new List<Holding>();
        while (reader.Read())
        {
            var stock = JsonSerializer.Deserialize<StockRow>(reader.GetString(0), ScreeningProtocol.Json)!;
            HoldingExit? exit = reader.IsDBNull(1) ? null : new(Enum.Parse<ExitReason>(reader.GetString(1)),
                reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            holdings.Add(new(stock, exit));
        }
        return new(runId, ParseDate(date), holdings.ToArray());
    }

    // 只依据实际返回的风险警示标记。停牌、证券表缺行、分红数据延迟均不能触发剔除。
    private void RecordRiskWarnings(IReadOnlyList<(string Code, string Name, DateOnly? ListDate)> rows,
        DateTimeOffset seen, SqliteTransaction transaction)
    {
        if (LatestPortfolio(false, transaction) is not { } runId) return;
        foreach (var row in rows)
        {
            if (!ValueDividendScreen.HasRiskWarning(row.Name)) continue;
            RecordExit(runId, row.Code, ExitReason.RiskWarning, "证券表风险警示 · " + row.Name, seen, transaction);
        }
    }

    private bool RecordExit(string runId, string code, ExitReason reason, string evidence, DateTimeOffset now,
        SqliteTransaction transaction)
    {
        using var command = Command("""
            INSERT INTO holding_exit(run_id,code,reason,evidence,recorded_utc)
            SELECT run_id,code,$reason,$evidence,$now FROM screening_row
            WHERE run_id=$id AND code=$code AND in_portfolio=1
            ON CONFLICT(run_id,code) DO NOTHING
            """, transaction, ("$id",runId), ("$code",code), ("$reason",reason.ToString()),
            ("$evidence",evidence), ("$now",Text(now)));
        return command.ExecuteNonQuery() == 1;
    }

    // 只接受当前组合中已保存的“不通过”结论，检查时间用于防止旧页面误用新依据。
    public HoldingExit? RemoveHolding(string runId, string code, RemovalRequest request, DateTimeOffset now)
    {
        if (request.Reason != ExitReason.MajorFinding &&
            !(request.Item == CheckItem.Dividend && request.Reason is ExitReason.DividendCut or ExitReason.DividendCancelled))
            return null;
        using var transaction = Begin();
        if (LatestPortfolio(code.StartsWith("HK.", StringComparison.Ordinal), transaction) != runId) return null;
        var note = Scalar("""
            SELECT note FROM manual_check WHERE run_id=$id AND code=$code AND item=$item
              AND decision='Fail' AND checked_utc=$time
            """, transaction, ("$id",runId), ("$code",code), ("$item",request.Item.ToString()),
            ("$time",Text(request.CheckedAt))) as string;
        if (string.IsNullOrWhiteSpace(note) || !RecordExit(runId, code, request.Reason, note, now, transaction)) return null;
        transaction.Commit();
        return new(request.Reason, note, now);
    }
}
