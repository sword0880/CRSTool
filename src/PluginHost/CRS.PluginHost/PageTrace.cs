global using CRS.Plugin.Telemetry;
using System.Diagnostics;
using PageSample = (string Kind, string Operation, string Result, long Milliseconds, int? Rows, int Retries, System.Guid Request);

namespace CRS.Plugin.Telemetry;

// 同一份源码编入宿主与两个界面插件。跨加载上下文只传 BCL 值，旧宿主不接收时静默跳过。
internal sealed class PageTrace(object? context = null)
{
    private readonly IProgress<PageSample>? sink = context as IProgress<PageSample>;
    internal void Open(string operation) => Emit(("导航", operation, "Ok", 0, null, 0, default));
    internal Measurement Begin(string kind, string operation, Guid request = default) => new(this, kind, operation, request);

    private void Emit(PageSample sample)
    {
        try { sink?.Report(sample); }
        catch (Exception) { /* 诊断故障不能改变请求结果或遮蔽业务异常。 */ }
    }

    internal sealed class Measurement(PageTrace trace, string kind, string operation, Guid request) : IDisposable
    {
        private readonly long started = Stopwatch.GetTimestamp();
        private string result = "未完成";
        private int? rows;
        internal int Retries { get; set; }
        internal string? LastResponse { get; set; }
        internal void Complete(int? count = null, string code = "Ok") { result = code; rows = count; }
        internal void Fail(Exception error, string? code = null) =>
            result = error is OperationCanceledException ? "取消" : code ?? error.GetType().Name;
        public void Dispose() => trace.Emit((kind, operation, result,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, rows, Retries, request));
    }
}
