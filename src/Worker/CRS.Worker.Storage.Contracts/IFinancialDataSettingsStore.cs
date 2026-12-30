using System.Security.Cryptography;
using CRS.Worker.Ipc;
using CRS.Common.Net;
namespace CRS.Worker.Service;

public sealed record FinancialDataCredential(FinancialDataSettings Settings, string Key)
{
    public override string ToString() => Settings.ToString();
}

public interface IFinancialDataSettingsStore
{
    FutuCredential ReadFutu();
    FutuConnection ReadFutuConnection(string sid);
    FutuConnection SaveFutuConnection(string sid,FutuConnectionEdit edit);
    FutuCredential ReadPersonalFutu(string sid);
    FutuSettings SavePersonalFutu(string sid, FutuEdit edit);
    FutuSettings SaveFutu(FutuEdit edit);
    void RecordFutu(long revision, string status, DateTimeOffset? success);
    FinancialDataCredential ReadFinancialData();
    FinancialDataSettings SaveFinancialData(FinancialDataEdit edit);
    void RecordFinancialData(long revision, string status, DateTimeOffset? success);
}

public sealed record FutuCredential(FutuSettings Settings, string AppKey, byte[] PrivateKey) : IDisposable
{
    public override string ToString() => Settings.Configuration.ToString();
    public void Dispose() => CryptographicOperations.ZeroMemory(PrivateKey);
}
