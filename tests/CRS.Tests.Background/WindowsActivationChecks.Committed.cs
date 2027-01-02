using System.Security.Cryptography;
using CRS.Worker.Ipc;
using CRS.Worker.Service;
using static CRS.Worker.Service.WindowsSnapshotFormat;

internal static partial class WindowsActivationChecks
{
    private const string ChangedCron = "0 17 * * * ?";
    private const string FixtureSid = "S-1-5-21-1-2-3-1000";

    // 子进程只在已复验的合成活动副本中改动暂停计划，不启动调度器。
    private static void CommitAndExit(string output, Guid request)
    {
        var active = Path.Combine(output, "active");
        var key = ServiceKey.OpenExisting(active);
        try
        {
            using var store = new EncryptedTaskRepository(Path.Combine(active, "data", Scheduler), key);
            var plan = store.Plans().Single();
            Require(!plan.Enabled && plan.Cron != ChangedCron);
            store.AcceptCommand(new BackgroundRequest(WorkerProtocol.Version, request, "ChangeSchedule",
                plan.PluginId, plan.JobId, ChangedCron, plan.TimeZoneId, plan.Revision), FixtureSid);
            store.Save(plan with { Cron = ChangedCron }, plan.Revision, request);
            // 故意不 Dispose 仓储，让新进程面对已提交但尚未正常关库的 WAL。
            Environment.Exit(80);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static async Task CheckCommittedChangeAsync(string extracted, string output, Approval approval,
        byte[] key, byte[] secret, CancellationToken token)
    {
        var id = approval.Request;
        await PrepareAsync(extracted, output, approval, approval, key, secret, true, token);
        await PromoteAsync(output, approval, secret, true, token);
        var active = Path.Combine(output, "active");
        var schedule = Path.Combine(active, "data", Scheduler);
        var proof = await HashFileAsync(Path.Combine(active, "proof.bin"), token);
        await CrashAsync(id, "joint-committed", 80, token, approval, secret);
        var wal = schedule + "-wal";
        Require(new FileInfo(wal).Length > 32);
        var committed = await HashFileAsync(wal, token);
        var database = await HashFileAsync(schedule, token);
        // 先验证拒绝覆盖，再开库。提前开库可能触发检查点，掩盖遗漏 WAL 的问题。
        await Reject<InvalidDataException>(() => VerifyAsync(output, approval, secret, true, token));
        await Reject<IOException>(() => PrepareAsync(extracted, output, approval, approval, key, secret, true, token));
        Require(!Path.Exists(Path.Combine(output, "pending")));
        Require((await HashFileAsync(wal, token)).SequenceEqual(committed));
        Require((await HashFileAsync(schedule, token)).SequenceEqual(database));
        Require((await HashFileAsync(Path.Combine(active, "proof.bin"), token)).SequenceEqual(proof));
        Console.WriteLine("PASS 提交后进程退出，旧联合回执拒绝带 WAL 的目录，重建未覆盖活动库、WAL 或回执。");

        var local = ServiceKey.OpenExisting(active);
        try
        {
            using var store = new EncryptedTaskRepository(schedule, local);
            var plan = store.Plans().Single();
            var receipt = store.FindCommand(id, FixtureSid);
            Require(receipt is { State: "Completed", Code: "Ok" } && receipt.RequestId == id);
            var command = store.ReadCommand(id);
            Require(command.Command == "ChangeSchedule" && command.Cron == ChangedCron &&
                command.ExpectedRevision + 1 == plan.Revision && plan.Cron == ChangedCron && !plan.Enabled);
            Require(store.AcceptCommand(command, FixtureSid) == receipt && store.Plans().Single() == plan);
        }
        finally { CryptographicOperations.ZeroMemory(local); }

        // 正常关库后新增的命令事实仍与切换时不一致，不能把原回执当作当前状态证明。
        await Reject<InvalidDataException>(() => VerifyAsync(output, approval, secret, true, token));
        await VaultProcessAsync(id, "active", token);
        Require(await ArchiveHashAsync(id, token) == approval.DesktopArchive);
        Console.WriteLine("PASS 重开保留暂停计划的新表达式、版本及终态命令，重复请求未重写，桌面绩效冻结重放通过。");
    }
}
