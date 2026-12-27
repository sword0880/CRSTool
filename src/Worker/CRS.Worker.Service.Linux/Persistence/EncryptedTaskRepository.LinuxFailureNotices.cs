using CRS.Timing;

namespace CRS.Worker.Service;

internal sealed record LinuxFailureNotice(string ExecutionId, string PluginId, string JobId, string Result, DateTimeOffset At);

internal interface ILinuxFailureNoticeReader
{
    (IReadOnlyList<LinuxFailureNotice> Rows, long? Next) ReadLinuxFailureNotices(long? before, int pageSize);
}
internal partial interface IWorkerRepository : ILinuxFailureNoticeReader { }

public sealed partial class EncryptedTaskRepository
{
    (IReadOnlyList<LinuxFailureNotice> Rows, long? Next) ILinuxFailureNoticeReader.ReadLinuxFailureNotices(long? before, int pageSize) => Persist(() =>
    {
        lock (gate)
        {
            // 仅回读已有队列元数据，不更新渠道处理状态；按入队顺序分页，兼容旧库的时间文本。
            using var query = Command("""
                SELECT rowid,id,plugin,job,result,utc FROM task_failure_notice
                WHERE rowid <= $through ORDER BY rowid DESC LIMIT $limit
                """, ("$through", before is { } cursor ? cursor - 1 : long.MaxValue), ("$limit", pageSize + 1));
            using var reader = query.ExecuteReader();
            var rows = new List<LinuxFailureNotice>(pageSize);
            long last = 0;
            while (reader.Read())
            {
                if (rows.Count == pageSize) return (rows, (long?)last);
                last = reader.GetInt64(0);
                rows.Add(new(reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    BeijingClock.Parse(reader.GetString(5))));
            }
            return (rows, (long?)null);
        }
    });
}
