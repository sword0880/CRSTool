using CRS.Worker.Ipc;
using System.Security.Cryptography;
using CRS.Common.Net;

namespace CRS.Worker.Service;

public sealed partial class EncryptedTaskRepository
{
    public FutuCredential ReadFutu() => ReadCredential(null);
    public FutuCredential ReadPersonalFutu(string sid)
    {
        lock (gate)
        {
            var personal=ReadCredential(Owner(sid));
            var config=personal.Settings.Configuration;
            if (!config.Status.StartsWith("Shared/",StringComparison.Ordinal)) return personal;
            personal.Dispose();
            var shared=ReadFutu();
            // 旧客户端若改写过行情配置，旧绑定不得继承新密钥的账户权限。
            if (config.Status!=Binding(shared.Settings.Configuration.Revision))
            {
                shared.Dispose();
                return new(new(config with {Enabled=false,Status="ConfigurationChanged"},""),"",[]);
            }
            var account=config with {HasKey=shared.Settings.Configuration.HasKey,Status=config.Enabled?"NotTested":"Disabled"};
            return shared with {Settings=new(account,shared.Settings.PublicKey)};
        }
    }

    private static string Binding(long revision) => "Shared/"+revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private void EnsurePersonalTable() => Execute("""
        CREATE TABLE IF NOT EXISTS futu_private_read(
          sid TEXT PRIMARY KEY,enabled INTEGER NOT NULL,app_key TEXT NOT NULL,private_key BLOB NOT NULL,
          public_key TEXT NOT NULL,revision INTEGER NOT NULL,status TEXT NOT NULL,last_success TEXT)
        """);
    private string? SharedOwner() => Scalar("SELECT sid FROM futu_private_read WHERE status LIKE 'Shared/%' LIMIT 1") as string;

    public FutuConnection ReadFutuConnection(string sid) => Persist(() =>
    {
        lock (gate)
        {
            using var quote=ReadFutu();
            using var account=ReadPersonalFutu(sid);
            var owner=SharedOwner();
            return new FutuConnection(quote.Settings,account.Settings,owner==sid,owner!=null && owner!=sid);
        }
    });

    public FutuConnection SaveFutuConnection(string sid,FutuConnectionEdit edit) => Persist(() =>
    {
        lock (gate)
        {
            using var tx=db.BeginTransaction();
            var old=ReadFutuConnection(sid);
            var change=edit.Quote;
            if (old.OtherOwner || change.Revision!=old.Quote.Configuration.Revision ||
                edit.AccountRevision!=old.Account.Configuration.Revision) throw new InvalidDataException("RevisionConflict");
            if (edit.AccountEnabled && (!edit.AccountConfirmed || change.Clear || change.Generate) ||
                change.Generate && old.Account.PublicKey.Length>0 ||
                !change.Clear && old.NeedsChoice && edit.UseAccountKey==null ||
                edit.UseAccountKey==true && (old.Shared || old.Account.PublicKey.Length==0))
                throw new InvalidDataException("InvalidCredential");
            var useAccount=!old.Shared && old.Account.PublicKey.Length>0 &&
                (old.Quote.PublicKey.Length==0 || edit.UseAccountKey==true);
            using var source=ReadCredential(useAccount?sid:null);
            if (!change.Clear && !change.Generate && source.PrivateKey.Length==0) throw new InvalidDataException("MissingKeyPair");
            if (edit.AccountEnabled && string.IsNullOrWhiteSpace(change.AppKey) && source.AppKey.Length==0)
                throw new InvalidDataException("InvalidCredential");
            var saved=WriteCredential(null,change,source);
            // 只存一份签名材料。个人行仅保存当前用户的授权开关、引用版本和独立的账户修订号。
            var previous=old.Account.Configuration;
            var unchanged=old.Shared && !change.Clear && previous.Enabled==edit.AccountEnabled &&
                previous.Status!="ConfigurationChanged" && (string.IsNullOrWhiteSpace(change.AppKey) || change.AppKey.Trim()==source.AppKey);
            var revision=unchanged?previous.Revision:checked(previous.Revision+1);
            Execute("""
                INSERT INTO futu_private_read(sid,enabled,app_key,private_key,public_key,revision,status,last_success)
                VALUES($sid,$enabled,'',X'','',$rev,$status,NULL)
                ON CONFLICT(sid) DO UPDATE SET enabled=excluded.enabled,app_key='',private_key=X'',public_key='',
                    revision=excluded.revision,status=excluded.status,last_success=NULL
                """,("$sid",sid),("$enabled",edit.AccountEnabled?1:0),("$rev",revision),
                ("$status",change.Clear?"NotConfigured":Binding(saved.Configuration.Revision)));
            var result=ReadFutuConnection(sid);
            tx.Commit();
            return result;
        }
    });

    private static string Owner(string sid) => !string.IsNullOrWhiteSpace(sid) ? sid : throw new UnauthorizedAccessException();

    private FutuCredential ReadCredential(string? sid) => Persist<FutuCredential>(() =>
    {
        lock (gate)
        {
            if (sid != null) EnsurePersonalTable();
            using var query = sid is null
                ? Command("SELECT enabled,app_key,private_key,public_key,revision,status,last_success FROM futu_settings WHERE id=1")
                : Command("SELECT enabled,app_key,private_key,public_key,revision,status,last_success FROM futu_private_read WHERE sid=$sid", ("$sid",sid));
            using var row = query.ExecuteReader();
            if (!row.Read()) return new(new(new(false, false, 0, "NotConfigured", null), ""), "", []);
            var appKey = row.GetString(1);
            var settings = new FinancialDataSettings(row.GetBoolean(0), appKey.Length != 0, row.GetInt64(4), row.GetString(5),
                row.IsDBNull(6) ? null : DateTimeOffset.Parse(row.GetString(6), System.Globalization.CultureInfo.InvariantCulture));
            return new(new(settings, row.GetString(3)), appKey, (byte[])row[2]);
        }
    });

    public FutuSettings SaveFutu(FutuEdit edit) => SaveCredential(null, edit);
    public FutuSettings SavePersonalFutu(string sid, FutuEdit edit) => SaveCredential(Owner(sid), edit);
    private FutuSettings SaveCredential(string? sid, FutuEdit edit) => Persist<FutuSettings>(() =>
    {
        // 密钥只初始化一次。重复点击、陈旧窗口均不能替换已登记的公钥。
        lock (gate)
        {
            using var old = ReadCredential(sid);
            EnsurePersonalTable();
            if (SharedOwner() is {} owner && (sid==null || sid==owner)) throw new InvalidDataException("SharedCredential");
            if (old.Settings.Configuration.Revision != edit.Revision) throw new InvalidDataException("RevisionConflict");
            return WriteCredential(sid,edit,old);
        }
    });

    private FutuSettings WriteCredential(string? sid,FutuEdit edit,FutuCredential old)
    {
        var appKey = edit.Clear ? "" : string.IsNullOrWhiteSpace(edit.AppKey) ? old.AppKey : edit.AppKey.Trim();
        if ((edit.Generate && (edit.Clear || old.PrivateKey.Length != 0 || appKey.Length != 0)) ||
            (edit.Enabled && appKey.Length == 0) || (appKey.Length != 0 && old.PrivateKey.Length == 0) ||
            appKey.Length > 256 || appKey.Any(c => c < '!' || c > '~'))
            throw new InvalidDataException("InvalidCredential");

        using var rsa = edit.Generate ? RSA.Create(2048) : null;
        var publicKey = edit.Clear ? "" : rsa?.ExportSubjectPublicKeyInfoPem() ?? old.Settings.PublicKey;
        byte[] key = edit.Clear ? [] : rsa?.ExportPkcs8PrivateKey() ?? old.PrivateKey;
        try
        {
            var revision = checked(edit.Revision + 1);
            var status = edit.Enabled ? "NotTested" : appKey.Length == 0 ? "NotConfigured" : "Disabled";
            var target = sid is null ? "futu_settings(id," : "futu_private_read(sid,";
            Execute($"""
                INSERT INTO {target}enabled,app_key,private_key,public_key,revision,status,last_success)
                VALUES($owner,$enabled,$app,$key,$public,$rev,$status,NULL)
                ON CONFLICT DO UPDATE SET enabled=excluded.enabled,app_key=excluded.app_key,
                private_key=excluded.private_key,public_key=excluded.public_key,revision=excluded.revision,
                status=excluded.status,last_success=NULL
                """, ("$owner",sid is null ? 1 : sid), ("$enabled", edit.Enabled ? 1 : 0), ("$app", appKey), ("$key", key),
                ("$public", publicKey), ("$rev", revision), ("$status", status));
            return new(new(edit.Enabled, appKey.Length != 0, revision, status, null), publicKey);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void RecordFutu(long revision, string status, DateTimeOffset? success) =>
        Persist(() => { lock (gate) Execute("UPDATE futu_settings SET status=$status,last_success=COALESCE($success,last_success) WHERE id=1 AND revision=$rev",
            ("$status",status), ("$success",success?.ToString("O")), ("$rev",revision)); });
}
