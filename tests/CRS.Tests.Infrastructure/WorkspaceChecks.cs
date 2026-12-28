using System.Security.Cryptography;
using System.Text;
using CRS.Application;
using CRS.Application.Abstractions;
using CRS.Domain;
using CRS.Infrastructure;
using Dapper;
using Npgsql;

internal static class WorkspaceChecks
{
    public static async Task RunAsync(bool postgres)
    {
        var root = Directory.CreateTempSubdirectory("crs-workspace-").FullName;
        var settings = new DesktopSettingsStore(root);
        var defaults = settings.Load();
        Check(defaults.Workspace == new WorkspaceDatabase() && settings.OpenArchive() is null, "默认 SQLite，未配置外部库");
        await settings.TestDatabaseAsync(defaults.Workspace, "", default);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var vault = new VaultManager();
        await vault.CreateAsync(Path.Combine(root, "vault"), password);
        await TestStores.Enroll(vault);
        var local = (LocalStore)vault.Repository;
        var sqlite = local.OpenWorkspace(defaults.Workspace);
        Check(await sqlite.Plugin("crs.xueqiu-watch").ReadAsync("draft", default) is null,
            "旧保险库首次读取偏好返回未配置");
        using (var source = vault.OpenForTest())
            Check(source.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE name LIKE 'crs_workspace%'") == 0,
                "只读设置没有更改原保险库结构");
        var secret = Environment.GetEnvironmentVariable("CRS_TEST_PG_PASSWORD");
        await Verify(sqlite, "sqlite");
        if (!postgres) return;
        if (string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("缺少临时实例密码。");
        var db = new WorkspaceDatabase("PostgreSQL", "127.0.0.1", 56339, "crs_isolated_" + Guid.NewGuid().ToString("N"), "crstest");
        var cfg = new NpgsqlConnectionStringBuilder { Host=db.Host, Port=db.Port, Username=db.Username,
            Database="postgres", Password=secret, Pooling=false, SslMode=SslMode.Disable };
        using (var admin = new NpgsqlConnection(cfg.ConnectionString)) admin.Execute("CREATE DATABASE " + db.Database);
        await Reject(() => settings.TestDatabaseAsync(db with { Host="192.0.2.1" },secret,default));
        await Reject(() => settings.TestDatabaseAsync(db with { Port=1 },secret,default));
        await Reject(() => settings.SaveDatabaseAsync(defaults with { Workspace=db }, "bad-"+secret));
        Check(!File.Exists(settings.SettingsPath), "拒绝外部地址、连接失败和错误口令，不保存失败配置");
        await settings.SaveDatabaseAsync(defaults with { Workspace=db }, secret);
        var saved = settings.Load().Workspace;
        Check(saved.ProtectedCredential.Length > 0 && !File.ReadAllText(settings.SettingsPath).Contains(secret), "密码由当前用户保护");
        await settings.TestDatabaseAsync(saved, "", default);
        await Reject(() => settings.TestDatabaseAsync(saved with { Database="postgres" }, "", default));
        cfg.Database = db.Database;
        using var c = new NpgsqlConnection(cfg.ConnectionString);
        c.Open();
        Check(c.ExecuteScalar<bool>("SELECT to_regclass('crs_workspace') IS NULL"), "测试事务回滚，未留下表");
        var external = local.OpenWorkspace(saved);
        await Verify(external,"postgres");
        Check(await sqlite.Plugin("crs.xueqiu-watch").ReadAsync("draft",default)=="sqlite", "切换未覆盖原库");
        var other = TestStores.Create(Path.Combine(root,"other")).OpenWorkspace(saved);
        Check(await other.Plugin("crs.xueqiu-watch").ReadAsync("draft",default) is null,"不同保险库隔离");
        Check(c.Query<byte[]>("SELECT body FROM crs_workspace").All(x=>!Encoding.UTF8.GetString(x).Contains("postgres")),
            "数据库无可见偏好明文");
        var id = Guid.NewGuid();
        var history = external.ChatHistory;
        await history.AppendAsync(id,"synthetic","model",0,new("私人问答样例","检索验证",[1,2,3]),default);
        await history.AppendAsync(id,"synthetic","model",1,new("second","第二条"),default);
        Check((await history.SearchAsync("检索",default)).Single().Id == id &&
            (await history.ReadAsync(id,default)) is { Revision:2, Entries.Count:2 } chat &&
            chat.Entries[0].Screenshot!.SequenceEqual(new byte[]{1,2,3}) && await other.ChatHistory.ReadAsync(id,default) is null &&
            c.Query<byte[]>("SELECT body FROM crs_workspace").All(x=>!Encoding.UTF8.GetString(x).Contains("私人问答样例")), "聊天、截图加密读写和隔离搜索");
        await Reject(() => history.AppendAsync(id,"synthetic","model",1,new("冲突","过期提交"),default));
        await history.DeleteAsync(id,default);
        Check(await history.ReadAsync(id,default) is null, "拒绝过期修订，整组删除");
        c.Execute("UPDATE crs_workspace_version SET version=999");
        await Reject(() => external.Plugin("crs.xueqiu-watch").ReadAsync("draft",default));
        c.Execute("UPDATE crs_workspace_version SET version=1");
        var result = new CalculationResult { Year=2025, SnapshotId="SYNTHETIC-ARCHIVE", Summary=new(100,0,0,20,0,0,20),
            CoveredAccounts=["SYNTHETIC-ONLY"] };
        local.Save(result);
        var archive = settings.OpenArchive()!;
        var archiveId = await archive.CreateAsync(vault, default);
        Check(c.Query<byte[]>("SELECT body FROM crs_workspace WHERE scope LIKE 'archive.%'").All(x =>
            !Encoding.UTF8.GetString(x).Contains("SYNTHETIC-ONLY")), "归档未暴露合成账户");
        var file = Path.Combine(root, "test.crsbak");
        await archive.ExtractAsync(archiveId, file, default);
        using var restored = new VaultManager();
        var target = Path.Combine(root,"restore");
        var next = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await restored.RestoreAsync(file,target,password,false,next);
        await restored.UnlockAsync(target,next);
        await TestStores.Authenticate(restored);
        var copy = ((LocalStore)restored.Repository).Load(result.SnapshotId);
        Check(copy.Summary == result.Summary && copy.CoveredAccounts.SequenceEqual(result.CoveredAccounts),
            "合成税务汇总、账户和来源标识恢复一致");
        Check(await ((LocalStore)restored.Repository).OpenWorkspace(new()).Plugin("crs.xueqiu-watch").ReadAsync("draft",default)=="sqlite",
            "SQLCipher 完整快照经 PostgreSQL 分块归档，提取并恢复至新库");
        c.Execute("DELETE FROM crs_workspace WHERE item='00001'");
        var broken=Path.Combine(root,"broken.crsbak");
        await Reject(() => archive.ExtractAsync(archiveId, broken, default));
        Check(!File.Exists(broken), "损坏归档不产生目标文件");
        c.Execute("UPDATE crs_workspace SET body=decode('00','hex') WHERE item='draft'");
        await Reject(() => external.Plugin("crs.xueqiu-watch").ReadAsync("draft", default));
        vault.Lock();
        await Reject(() => external.Plugin("crs.xueqiu-watch").WriteAsync("locked","test",default));
        await Reject(() => history.SearchAsync("",default));
        Check(true,"拒绝损坏密文和已锁定旧会话");

        async Task Verify(WorkspaceStore workspace,string value)
        {
            var plugin = workspace.Plugin("crs.xueqiu-watch");
            await plugin.WriteAsync("draft",value,default);
            await Reject(() => workspace.Run("plugin.crs.xueqiu-watch", tx =>
            {
                tx.Put("draft",1,"不应提交");
                return tx.Put("draft",1,"修订冲突");
            },default));
            Check(await plugin.ReadAsync("draft",default)==value && await workspace.Plugin("crs.national-team").ReadAsync("draft",default) is null,
                value+" 事务中途冲突整体回滚与插件作用域隔离");
        }

        async Task Reject(Func<Task> work)
        {
            try { await work(); }
            catch (CrsException e) when (!e.ToString().Contains(secret ?? "never-expose")) { return; }
            throw new InvalidOperationException("预期拒绝操作。");
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }
}
