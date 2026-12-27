using CRS.Worker.Ipc;
using System.Security.Cryptography;
using CRS.Common.Net;

namespace CRS.Worker.Service;

public sealed partial class EncryptedTaskRepository
{
    public FutuCredential ReadFutu() => Persist<FutuCredential>(() =>
    {
        lock (gate)
        {
            using var query = Command("SELECT enabled,app_key,private_key,public_key,revision,status,last_success FROM futu_settings WHERE id=1");
            using var row = query.ExecuteReader();
            if (!row.Read()) return new(new(new(false, false, 0, "NotConfigured", null), ""), "", []);
            var appKey = row.GetString(1);
            var settings = new FinancialDataSettings(row.GetBoolean(0), appKey.Length != 0, row.GetInt64(4), row.GetString(5),
                row.IsDBNull(6) ? null : DateTimeOffset.Parse(row.GetString(6), System.Globalization.CultureInfo.InvariantCulture));
            return new(new(settings, row.GetString(3)), appKey, (byte[])row[2]);
        }
    });

    public FutuSettings SaveFutu(FutuEdit edit) => Persist<FutuSettings>(() =>
    {
        // 密钥只初始化一次。重复点击、陈旧窗口均不能替换已登记的公钥。
        lock (gate)
        {
            using var old = ReadFutu();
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
                Execute("""
                    INSERT INTO futu_settings(id,enabled,app_key,private_key,public_key,revision,status,last_success)
                    VALUES(1,$enabled,$app,$key,$public,$rev,$status,NULL)
                    ON CONFLICT(id) DO UPDATE SET enabled=excluded.enabled,app_key=excluded.app_key,
                    private_key=excluded.private_key,public_key=excluded.public_key,revision=excluded.revision,
                    status=excluded.status,last_success=NULL
                    """, ("$enabled", edit.Enabled ? 1 : 0), ("$app", appKey), ("$key", key),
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
