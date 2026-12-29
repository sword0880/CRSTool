using CRS.Worker.Ipc;
using System.Security.Cryptography;
using CRS.Common.Net;

namespace CRS.Worker.Service;

public sealed partial class EncryptedTaskRepository
{
    public FutuCredential ReadFutu() => ReadCredential(null);
    public FutuCredential ReadPersonalFutu(string sid) => ReadCredential(Owner(sid));

    private static string Owner(string sid) => !string.IsNullOrWhiteSpace(sid) ? sid : throw new UnauthorizedAccessException();

    private FutuCredential ReadCredential(string? sid) => Persist<FutuCredential>(() =>
    {
        lock (gate)
        {
            // 本机管理管道认证的 Windows 用户独立持有账户密钥。旧行情配置不授予账户访问权。
            if (sid != null)
                Execute("""
                    CREATE TABLE IF NOT EXISTS futu_private_read(
                      sid TEXT PRIMARY KEY,enabled INTEGER NOT NULL,app_key TEXT NOT NULL,private_key BLOB NOT NULL,
                      public_key TEXT NOT NULL,revision INTEGER NOT NULL,status TEXT NOT NULL,last_success TEXT)
                    """);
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
            if (old.Settings.Configuration.Revision != edit.Revision) throw new InvalidDataException("RevisionConflict");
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
    });

    public void RecordFutu(long revision, string status, DateTimeOffset? success) =>
        Persist(() => { lock (gate) Execute("UPDATE futu_settings SET status=$status,last_success=COALESCE($success,last_success) WHERE id=1 AND revision=$rev",
            ("$status",status), ("$success",success?.ToString("O")), ("$rev",revision)); });
}
