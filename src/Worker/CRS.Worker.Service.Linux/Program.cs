using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Notifications;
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
        return await RunControlAsync(controlRuntime, ParseServiceUid(expectedUid), loginAction: null, stopping.Token);

    if (args is ["--xueqiu-login", var loginAction, var loginRuntime, var loginUid])
        return await RunControlAsync(loginRuntime, ParseServiceUid(loginUid), loginAction, stopping.Token);

    if (args is ["--check-smtp-configuration" or "--check-webhook-configuration"])
    {
        if (LinuxSocketIdentity.CurrentUser != 0 || !Console.IsInputRedirected)
            throw new UnauthorizedAccessException("通知凭据检查需要本机管理员和标准输入。");
        using var stream = Console.OpenStandardInput();
        if (args[0] == "--check-smtp-configuration") _ = await LinuxSmtpConfiguration.ReadAsync(stream, stopping.Token);
        else _ = await WebhookSettingsStore.ReadAsync(stream, stopping.Token);
        return 0;
    }

    if (args is ["--verify-windows-snapshot", _, _, _] or ["--stage-windows-snapshot" or "--stage-windows-transfer", _, _, _, _, _]
        or ["--verify-staged-windows-snapshot", _, _, _, _] or ["--prepare-windows-restore", _, _, _, _, _])
    {
        var preparation = args[0] == "--prepare-windows-restore";
        if ((LinuxSocketIdentity.CurrentUser == 0) != preparation || !Console.IsInputRedirected || !Guid.TryParseExact(args[2], "D", out var bundleId))
            throw new ArgumentException("恢复操作需要对应的系统身份、包标识和从标准输入提供的恢复秘密。");
        var secret = new byte[32];
        var extra = new byte[1];
        try
        {
            using var input = Console.OpenStandardInput();
            await input.ReadExactlyAsync(secret, stopping.Token);
            if (await input.ReadAsync(extra, stopping.Token) != 0) throw new InvalidDataException("恢复秘密长度有误。");
            if (preparation)
            {
                _ = await WindowsRestoreMaterializer.PrepareAsync(args[1], bundleId, args[3], args[4], AppContext.BaseDirectory,
                    args[5], secret, SystemdRestoreCredential.ProtectAsync, stopping.Token);
            }
            else if (args.Length == 4)
            {
                var report = await WindowsSnapshotAudit.VerifyAsync(args[1], bundleId, args[3], secret, stopping.Token);
                Console.WriteLine(JsonSerializer.Serialize(report));
            }
            else if (args.Length == 6)
            {
                var receipt = args[0] == "--stage-windows-transfer"
                    ? await WindowsSnapshotStaging.StageTransferAsync(args[1], bundleId, args[3], args[4], AppContext.BaseDirectory,
                        args[5], secret, stopping.Token)
                    : await WindowsSnapshotStaging.StageAsync(args[1], bundleId, args[3], args[4], AppContext.BaseDirectory,
                        args[5], secret, stopping.Token);
                Console.WriteLine(JsonSerializer.Serialize(receipt));
            }
            else
            {
                var receipt = await WindowsSnapshotStaging.VerifyAsync(args[1], bundleId, args[3], AppContext.BaseDirectory,
                    args[4], secret, stopping.Token);
                Console.WriteLine(JsonSerializer.Serialize(receipt));
            }
            return 0;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(extra);
        }
    }

    var runtime = RequiredDirectory("RUNTIME_DIRECTORY");
    if (args is ["--health"])
    {
        var health = await new LinuxWorkerHealthClient(runtime).GetHealthAsync(stopping.Token);
        Console.WriteLine(JsonSerializer.Serialize(health));
        return health.Code == "Ok" && health.Health?.State == "Running" ? 0 : 3;
    }

    var mode = args switch
    {
        [] => LinuxWorkerMode.Heartbeat,
        ["--run-heartbeat"] => LinuxWorkerMode.HeartbeatDiagnostic,
        ["--offline-business"] => LinuxWorkerMode.OfflineBusiness,
        ["--scheduled-business"] => LinuxWorkerMode.ScheduledBusiness,
        _ => throw new ArgumentException("未知的 Linux Worker 参数。")
    };
    await LinuxWorkerHost.RunAsync(RequiredDirectory("STATE_DIRECTORY"), runtime,
        RequiredDirectory("CREDENTIALS_DIRECTORY"), AppContext.BaseDirectory, mode, stopping.Token);
    return 0;
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
    return args is ["--control" or "--xueqiu-login" or "--check-smtp-configuration" or "--check-webhook-configuration"
        or "--prepare-windows-restore" or "--stage-windows-transfer", ..] ? 130 : 0;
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

static uint ParseServiceUid(string value) => uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) && uid != 0
    ? uid : throw new ArgumentException("需指定 Linux Worker 的非 root 服务 UID。");

static async Task<int> RunControlAsync(string directory, uint serviceUser, string? loginAction, CancellationToken token)
{
    if (LinuxSocketIdentity.CurrentUser != 0) throw new UnauthorizedAccessException("Worker 管理命令需要本机 root 身份。");
    var request = loginAction is null ? await ReadControlAsync(token) : await ReadLoginAsync(loginAction, token);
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

static Task<BackgroundRequest> ReadControlAsync(CancellationToken token) => ReadInputAsync(LinuxWorkerControlPolicy.MaximumRequestBytes,
    (buffer, length) => JsonSerializer.Deserialize<BackgroundRequest>(buffer.AsSpan(0, length))
        ?? throw new InvalidDataException("Worker 管理请求为空。"), token);

static async Task<BackgroundRequest> ReadLoginAsync(string action, CancellationToken token)
{
    var command = action switch
    {
        "status" => LinuxXueqiuLoginCommands.Status,
        "set" => LinuxXueqiuLoginCommands.Set,
        "clear" => LinuxXueqiuLoginCommands.Clear,
        _ => throw new ArgumentException("雪球登录设置仅支持 status、set、clear。")
    };
    string? cookie = null;
    if (command == LinuxXueqiuLoginCommands.Set)
    {
        if (!Console.IsInputRedirected) throw new ArgumentException("雪球登录凭据需要从标准输入管道传入。");
        cookie = await ReadInputAsync(LinuxXueqiuLoginCommands.MaximumCookieLength + 2, (buffer, length) =>
        {
            if (length > 0 && buffer[length - 1] == '\n')
            {
                length--;
                if (length > 0 && buffer[length - 1] == '\r') length--;
            }
            if (length is 0 or > LinuxXueqiuLoginCommands.MaximumCookieLength ||
                buffer.AsSpan(0, length).ContainsAnyExceptInRange((byte)' ', (byte)'~'))
                throw new InvalidDataException("雪球登录凭据需要一行有效的 Cookie 请求头。");
            return Encoding.ASCII.GetString(buffer, 0, length);
        }, token);
    }
    return new(WorkerProtocol.Version, Guid.NewGuid(), command, Payload: cookie);
}

static async Task<T> ReadInputAsync<T>(int maximum, Func<byte[], int, T> parse, CancellationToken token)
{
    using var input = Console.OpenStandardInput();
    var buffer = new byte[maximum + 1];
    try
    {
        var length = 0;
        while (length < buffer.Length)
        {
            var count = await input.ReadAsync(buffer.AsMemory(length), token);
            if (count == 0) return parse(buffer, length);
            length += count;
        }
        throw new InvalidDataException("Worker 管理请求超过长度上限。");
    }
    finally { CryptographicOperations.ZeroMemory(buffer); }
}
