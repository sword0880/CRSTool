using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using CRS.Worker.Ipc;
using CRS.Worker.Service.Linux;

if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("CRS_WORKER_LINUX_REQUIRES_LINUX");
    return 2;
}

using var stopping = new CancellationTokenSource();
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
try
{
    if (args is ["--control", var controlRuntime, var expectedUid])
    {
        if (!uint.TryParse(expectedUid, NumberStyles.None, CultureInfo.InvariantCulture, out var serviceUser) || serviceUser == 0)
            throw new ArgumentException("需指定 Linux Worker 的非 root 服务 UID。");
        return await RunControlAsync(controlRuntime, serviceUser, stopping.Token);
    }

    var runtime = RequiredDirectory("RUNTIME_DIRECTORY");
    if (args is ["--health"])
    {
        var health = await new LinuxWorkerHealthClient(runtime).GetHealthAsync(stopping.Token);
        Console.WriteLine(JsonSerializer.Serialize(health));
        return health.Code == "Ok" && health.Health?.State == "Running" ? 0 : 3;
    }

    if (args.Length != 0 && args is not ["--run-heartbeat"])
        throw new ArgumentException("未知的 Linux Worker 参数。");
    await LinuxWorkerHost.RunAsync(RequiredDirectory("STATE_DIRECTORY"), runtime,
        RequiredDirectory("CREDENTIALS_DIRECTORY"), AppContext.BaseDirectory, args.Length != 0, stopping.Token);
    return 0;
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
    return 0;
}
catch (Exception error)
{
    // 只记录固定类别，避免把凭据路径或数据库错误内容输出到日志。
    Console.Error.WriteLine($"CRS_WORKER_LINUX_FAILED:{error.GetType().Name}");
    return 1;
}

void Stop(PosixSignalContext context)
{
    context.Cancel = true;
    stopping.Cancel();
}

static string RequiredDirectory(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path
    ? path : throw new InvalidOperationException($"缺少 {variable}。");

static async Task<int> RunControlAsync(string directory, uint serviceUser, CancellationToken token)
{
    if (LinuxSocketIdentity.CurrentUser != 0) throw new UnauthorizedAccessException("Worker 管理命令需要本机 root 身份。");
    using var input = Console.OpenStandardInput();
    var buffer = new byte[LinuxWorkerControlPolicy.MaximumRequestBytes + 1];
    var length = 0;
    while (length < buffer.Length)
    {
        var count = await input.ReadAsync(buffer.AsMemory(length), token);
        if (count == 0) break;
        length += count;
    }
    if (length == buffer.Length) throw new InvalidDataException("Worker 管理请求超过长度上限。");
    var request = JsonSerializer.Deserialize<BackgroundRequest>(buffer.AsSpan(0, length))
        ?? throw new InvalidDataException("Worker 管理请求为空。");
    BackgroundResponse response;
    try { response = await new LinuxWorkerControlClient(directory, serviceUser).SendAsync(request, token); }
    catch (BackgroundServiceException error) when (error.OutcomeUnknown)
    {
        response = new(WorkerProtocol.Version, error.RequestId, error.Code);
    }
    Console.WriteLine(JsonSerializer.Serialize(response));
    return response.Code switch
    {
        "Ok" or "Accepted" or "AcceptedNeedsReconcile" or "Succeeded" => 0,
        "CommandOutcomeUnknown" => 4,
        _ => 3
    };
}
