using System.IO;
using System.Text.Json;
using CRS.Common.Net;
using CRS.Worker.Ipc;
namespace CRS.DesktopClient.Services;
internal sealed class WorkerFinancialDataGateway : IFinancialDataGateway
{
    private readonly BackgroundPipeClient client=new();
    public async Task<FinancialDataSettings> ReadSettingsAsync(CancellationToken token)
    {
        try { return await SendAsync<FinancialDataSettings>("GetFinancialDataSettings",null,token); }
        catch (Exception error) when(error is BackgroundServiceException or InvalidDataException or JsonException)
        { return new(false,false,0,"WorkerUnavailable",null); }
    }
    public Task<FinancialDataSettings> SaveAsync(FinancialDataEdit edit,CancellationToken token) => SendAsync<FinancialDataSettings>("SaveFinancialDataSettings",edit,token);
    public Task<FinancialDataSettings> TestAsync(CancellationToken token) => SendAsync<FinancialDataSettings>("TestFinancialDataSettings",null,token);
    public async Task<FinancialDataReply> FetchAsync(FinancialDataRequest request,CancellationToken token)
    {
        try { return await SendAsync<FinancialDataReply>("FetchFinancialData",request,token); }
        catch (Exception error) when(error is BackgroundServiceException or InvalidDataException or JsonException) { return new("WorkerUnavailable"); }
    }
    public Task<FutuSettings> ReadFutuAsync() => SendAsync<FutuSettings>("GetFutuSettings", null, CancellationToken.None);
    public Task<FutuSettings> SaveFutuAsync(FutuEdit edit) => SendAsync<FutuSettings>("SaveFutuSettings", edit, CancellationToken.None);
    public Task<FutuResult> QueryFutuAsync(string? code) => SendAsync<FutuResult>(
        code is null ? "TestFutuSettings" : "FetchFutuSnapshot", code, CancellationToken.None);
    internal Task<FutuSettings> PersonalAsync(FutuEdit? edit,CancellationToken token) =>
        SendAsync<FutuSettings>(edit == null ? "GetPersonalFutu" : "SavePersonalFutu",edit,token);
    internal Task<FutuAccountPage> AccountsAsync(FutuAccountRead read,CancellationToken token) =>
        SendAsync<FutuAccountPage>("ReadFutuAccount",read,token);
    private async Task<T> SendAsync<T>(string command,object? data,CancellationToken token)
    {
        var reply=await client.SendAsync(new(WorkerProtocol.Version,Guid.NewGuid(),command,Payload:data is string raw ? raw : data is null ? null : JsonSerializer.Serialize(data)),token);
        if (reply.Code!="Ok" || reply.Payload is null) throw new InvalidDataException(reply.Code);
        return JsonSerializer.Deserialize<T>(reply.Payload)??throw new InvalidDataException("InvalidResponse");
    }
}
