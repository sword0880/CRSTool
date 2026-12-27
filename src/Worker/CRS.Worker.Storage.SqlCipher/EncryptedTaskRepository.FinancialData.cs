using CRS.Worker.Ipc;
using CRS.Common.Net;
namespace CRS.Worker.Service;
public sealed partial class EncryptedTaskRepository : IFinancialDataSettingsStore
{
    public FinancialDataCredential ReadFinancialData() => Persist<FinancialDataCredential>(() =>
    {
        lock (gate)
        {
            using var query = Command("SELECT enabled,api_key,revision,status,last_success FROM financial_data_settings WHERE id=1");
            using var row = query.ExecuteReader();
            if (!row.Read()) return new(new(false,false,0,"NotConfigured",null),"");
            var secret = row.GetString(1);
            return new(new(row.GetBoolean(0),secret.Length>0,row.GetInt64(2),row.GetString(3),
                row.IsDBNull(4)?null:DateTimeOffset.Parse(row.GetString(4),System.Globalization.CultureInfo.InvariantCulture)),secret);
        }
    });
    public FinancialDataSettings SaveFinancialData(FinancialDataEdit edit) => Persist<FinancialDataSettings>(() =>
    {
        lock (gate)
        {
            var old=ReadFinancialData();
            if (edit.Revision!=old.Settings.Revision) throw new InvalidDataException("RevisionConflict");
            var secret=edit.ClearKey?"":string.IsNullOrWhiteSpace(edit.ApiKey)?old.Key:edit.ApiKey.Trim();
            if (secret.Length>512 || secret.Any(c=>char.IsControl(c)||char.IsWhiteSpace(c)) || (edit.Enabled && secret.Length==0))
                throw new InvalidDataException("InvalidCredential");
            var revision=checked(old.Settings.Revision+1);
            var status=edit.Enabled?"NotTested":"Disabled";
            Execute("INSERT INTO financial_data_settings VALUES(1,$enabled,$key,$rev,$status,NULL) ON CONFLICT(id) DO UPDATE SET enabled=excluded.enabled,api_key=excluded.api_key,revision=excluded.revision,status=excluded.status,last_success=NULL",
                ("$enabled",edit.Enabled?1:0),("$key",secret),("$rev",revision),("$status",status));
            return new(edit.Enabled,secret.Length>0,revision,status,null);
        }
    });
    public void RecordFinancialData(long revision,string status,DateTimeOffset? success)
    {
        Persist(() => { lock (gate) Execute("UPDATE financial_data_settings SET status=$status,last_success=COALESCE($success,last_success) WHERE id=1 AND revision=$rev",
            ("$status",status),("$success",success?.ToString("O")),("$rev",revision)); });
    }
}
