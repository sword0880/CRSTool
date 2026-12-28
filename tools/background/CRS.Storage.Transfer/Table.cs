using System.Globalization;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace CRS.Storage.Transfer;

// 所有表、列及排序键都来自固定清单。不得复制同库的供应商密钥、设置和汇率数据。
internal sealed record Table(string Name, string Columns, string Order, string? Identity = null)
{
    internal static readonly Table[] Tasks =
    [
        new("task", "plugin,job,name,cron,zone,enabled,revision,reconcile,not_before,failures", "plugin,job"),
        new("task_vpn", "plugin,job,node", "plugin,job"),
        new("execution", "id,plugin,job,scheduled,started,ended,result,checkpoint,attempt,rowid", "rowid", "rowid"),
        new("execution_progress", "execution,sequence,utc,detail", "execution,sequence"),
        new("task_latest", "plugin,job,id,started,result", "plugin,job"),
        new("command_request", "request,sid,command,payload,plugin,job,state,code,execution,created", "request"),
        new("audit", "id,utc,sid,request,command,result", "id", "id"),
        new("task_failure_notice", "id,plugin,job,result,utc,attempted,rowid", "rowid", "rowid")
    ];
    internal static readonly Table Budget = new("source_budget", "scope,source,next_ticks,blocked_ticks,failures", "source");
    internal string Target => (Name == "source_budget" ? "crs_budget." : "crs_tasks.") + Name;

    private IEnumerable<object[]> Read(SqliteConnection db, string scope)
    {
        using var cmd = db.CreateCommand();
        var fields = Columns.Split(',');
        var select = Columns;
        if (this == Budget)
        {
            select = "$scope,source,next_utc,blocked_utc,failures";
            cmd.Parameters.AddWithValue("$scope", scope);
        }
        cmd.CommandText = $"SELECT {select} FROM {Name} ORDER BY {Order}";
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var values = new object[fields.Length];
            rows.GetValues(values);
            for (var i = 0; i < fields.Length; ++i)
                values[i] = fields[i] switch
                {
                    "next_ticks" or "blocked_ticks" => DateTimeOffset.ParseExact((string)values[i], "O",
                        CultureInfo.InvariantCulture).UtcTicks,
                    "enabled" => values[i] switch
                    {
                        1L => true, 0L => false, _ => throw new InvalidDataException("无效任务开关。")
                    },
                    "reconcile" or "failures" or "attempt" => checked((int)(long)values[i]),
                    _ => values[i]
                };
            yield return values;
        }
    }

    internal void Copy(SqliteConnection source, NpgsqlConnection target, string scope, CancellationToken token)
    {
        using var writer = target.BeginBinaryImport($"COPY {Target} ({Columns}) FROM STDIN (FORMAT BINARY)");
        foreach (var row in Read(source, scope))
        {
            token.ThrowIfCancellationRequested();
            writer.StartRow();
            foreach (var value in row)
                switch (value)
                {
                    case DBNull: writer.WriteNull(); break;
                    case bool flag: writer.Write(flag); break;
                    case int number: writer.Write(number); break;
                    case long number: writer.Write(number); break;
                    case string text: writer.Write(text); break;
                    default: throw new InvalidDataException("不支持的快照字段类型。");
                }
        }
        writer.Complete();
    }

    internal string PgOrder => string.Join(",", Order.Split(',').Select(f => f == Identity || f == "sequence" ? f : f + " COLLATE \"C\""));

    internal long Verify(SqliteConnection source, NpgsqlConnection target, string scope, CancellationToken token)
    {
        // SQLite 默认按 UTF-8 字节排序。目标文本键显式用 C 排序，避免受本地语言影响。

        using var cmd = new NpgsqlCommand($"SELECT {Columns} FROM {Target}" +
            (this == Budget ? " WHERE scope=$1" : "") + $" ORDER BY {PgOrder}", target);
        if (this == Budget) cmd.Parameters.AddWithValue(scope);
        using var rows = cmd.ExecuteReader();
        long count = 0;
        var actual = new object[rows.FieldCount];
        foreach (var expected in Read(source, scope))
        {
            token.ThrowIfCancellationRequested();
            count++;
            if (!rows.Read() || rows.GetValues(actual) != actual.Length || !actual.SequenceEqual(expected))
                throw new InvalidDataException($"迁移回读不一致：{Name}");
        }
        if (rows.Read()) throw new InvalidDataException($"迁移后记录多于快照：{Name}");
        return count;
    }
}
