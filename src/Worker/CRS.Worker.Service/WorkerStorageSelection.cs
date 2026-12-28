using System.Text.Json;
using System.Text.Json.Serialization;
#if CRS_POSTGRESQL
using CRS.Worker.Storage.PostgreSql;
#endif

namespace CRS.Worker.Service;

// 从受宿主 ACL 保护的数据目录读取。保留已启用的配置副本，防止删除配置或换回默认包后误跑旧计划。
internal static class WorkerStorageSelection
{
    private const string Config = "storage-provider.json";
    private const string Active = "storage-provider.active";

    private static byte[]? Read(string path, Action<string> rejectLinks)
    {
        rejectLinks(path);
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is < 1 or > 4096) throw new InvalidDataException("存储配置大小不合法。");
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
    }

    internal static async Task<(IWorkerRepository Local, ITaskRepositorySession? Remote, ISourceBudgetStore Budgets)>
        OpenAsync(IWorkerStorageProvider storage, string directory, byte[] key, Action<string> rejectLinks,
            Action<string>? stage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = Read(Path.Combine(directory, Config), rejectLinks);
        var marker = Path.Combine(directory, Active);
        var active = Read(marker, rejectLinks);
        if (active != null && (bytes == null || !active.AsSpan().SequenceEqual(bytes)))
            throw new InvalidDataException("已绑定的存储配置缺失或发生变化，禁止自动切回旧任务库。");
        if (bytes == null)
        {
            var session = await storage.OpenAsync(directory, key, stage, token).ConfigureAwait(false);
            return (session.Repository, null, session.Budgets);
        }
#if CRS_POSTGRESQL
        var endpoint = JsonSerializer.Deserialize<PostgreSqlEndpoint>(bytes, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true
        }) ?? throw new InvalidDataException("缺少存储配置。");
        if (storage is not SqlCipherWorkerStorage cipher) throw new InvalidOperationException("缺少本地配置库。");
        var local = cipher.OpenAuxiliary(directory, key, stage);
        try
        {
            void Bind()
            {
                // 即使两个配置文件同时丢失，旧调度库也不能成为新的任务来源。
                SqlCipherWorkerStorage.FenceLocalTasks(local);
                if (active != null) return;
                // 必须在首次远端写入前持久化。写到一半断电时也会因配置不匹配而拒绝启动。
                using var stream = File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(bytes);
                stream.Flush(true);
            }
            var remote = endpoint.Open(Bind, stage, token);
            return (local, remote.Tasks, remote.Budgets);
        }
        catch { local.Dispose(); throw; }
#else
        throw new InvalidDataException("当前发行未启用 PostgreSQL，拒绝回退到本地任务库。");
#endif
    }
}
