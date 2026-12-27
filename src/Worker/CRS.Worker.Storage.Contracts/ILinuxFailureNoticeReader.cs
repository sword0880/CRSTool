#if !WINDOWS
using CRS.Timing;

namespace CRS.Worker.Service;

public sealed record LinuxFailureNotice(string ExecutionId, string PluginId, string JobId, string Result, DateTimeOffset At);

public interface ILinuxFailureNoticeReader
{
    (IReadOnlyList<LinuxFailureNotice> Rows, long? Next) ReadLinuxFailureNotices(long? before, int pageSize);
}
public partial interface ITaskRepositorySession : ILinuxFailureNoticeReader { }

#endif
