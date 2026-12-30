using CRS.Common.Net;
using CRS.Worker.Ipc;
using System.Text.Json;
namespace CRS.Worker.Service;
public sealed partial class BackgroundRuntime
{
    private async Task<BackgroundResponse> HandleFinancialDataAsync(BackgroundRequest request,BackgroundCaller caller,CancellationToken token)
    {
        var completed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await gate.WaitAsync(token);
        try
        {
            if (maintenance || fault is not null) return new(WorkerProtocol.Version,request.RequestId,fault??"Maintenance");
            activeQueries.Add(completed);
        }
        finally { gate.Release(); }
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(token,queryStopping.Token);
        try { return await HandleFinancialDataCoreAsync(request,caller,cancellation.Token); }
        catch (Exception error) when(StorageError(error))
        {
            await gate.WaitAsync(CancellationToken.None);
            try { await TripFaultAsync("StorageFault"); }
            finally { gate.Release(); }
            return new(WorkerProtocol.Version,request.RequestId,"StorageFault");
        }
        finally
        {
            await gate.WaitAsync(CancellationToken.None);
            try { activeQueries.Remove(completed);completed.TrySetResult(); }
            finally { gate.Release(); }
        }
    }
    private async Task<BackgroundResponse> HandleFinancialDataCoreAsync(BackgroundRequest request,BackgroundCaller caller,CancellationToken token)
    {
        BackgroundResponse Reply(string code,object? data=null) => new(WorkerProtocol.Version,request.RequestId,code,
            Payload:data is null?null:JsonSerializer.Serialize(data));
        if (financialData is null) return Reply("UnknownCommand");
        if (fault is not null) return Reply(fault);
        if (request.Command == "GetFutuSettings") return Reply("Ok", financialData.ReadFutu());
        if (request.Command=="GetFinancialDataSettings") return Reply("Ok",financialData.Read());
        if (request.Command=="FetchFinancialData")
        {
            var query=JsonSerializer.Deserialize<FinancialDataRequest>(request.Payload??"")??throw new InvalidDataException();
            if (query.Kind!="index") return Reply("InvalidRequest");
            return Reply("Ok",await financialData.FetchAsync("performance",query,token));
        }
        if (!caller.CanManage) return Reply("Forbidden");
        if (request.Command == "GetFutuConnection") return Reply("Ok",financialData.ReadFutuConnection(caller.Sid));
        if (request.Command == "SaveFutuConnection")
        {
            try
            {
                var edit=JsonSerializer.Deserialize<FutuConnectionEdit>(request.Payload??"");
                if (edit?.Quote==null) return Reply("InvalidSettings");
                var saved=financialData.SaveFutuConnection(caller.Sid,edit);
                repository.Audit(caller.Sid,request.RequestId,request.Command,"Ok");
                return Reply("Ok",saved);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException) { return Reply("InvalidSettings"); }
        }
        if (request.Command == "GetPersonalFutu")
        {
            using var personal = financialData.ReadPersonalFutu(caller.Sid);
            return Reply("Ok", personal.Settings);
        }
        if (request.Command == "ReadFutuAccount")
        {
            var read = JsonSerializer.Deserialize<FutuAccountRead>(request.Payload ?? "");
            if (read is null) return Reply("InvalidRequest");
            var page = await financialData.ReadAccountAsync(caller.Sid, read, token);
            return Reply("Ok", page);
        }
        if (request.Command is "SaveFutuSettings" or "SavePersonalFutu")
        {
            try
            {
                var edit = JsonSerializer.Deserialize<FutuEdit>(request.Payload ?? "");
                if (edit is null) return Reply("InvalidSettings");
                var saved = request.Command == "SavePersonalFutu"
                    ? financialData.SavePersonalFutu(caller.Sid, edit) : financialData.SaveFutu(edit);
                repository.Audit(caller.Sid, request.RequestId, request.Command, "Ok");
                return Reply("Ok", saved);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException) { return Reply("InvalidSettings"); }
        }
        if (request.Command is "TestFutuSettings" or "FetchFutuSnapshot")
        {
            var symbol = request.Command == "FetchFutuSnapshot" ? request.Payload ?? "" : null;
            var query = await financialData.QueryFutuAsync(symbol, token);
            repository.Audit(caller.Sid, request.RequestId, request.Command, query.Status);
            return Reply("Ok", query);
        }
        if (request.Command == "ProbeFutuTrading")
        {
            FutuTradeProbeRequest? probe;
            try { probe = JsonSerializer.Deserialize<FutuTradeProbeRequest>(request.Payload ?? ""); }
            catch (JsonException) { probe = null; }
            if (probe is null) return Reply("InvalidRequest");
            var report = await financialData.ProbeFutuTradingAsync(caller.Sid,probe, token);
            repository.Audit(caller.Sid, request.RequestId, request.Command, report.Status);
            return Reply("Ok", report);
        }
        if (request.Command == "ProbeFinancialDataset")
        {
            FinancialDatasetRequest? dataset;
            try { dataset = JsonSerializer.Deserialize<FinancialDatasetRequest>(request.Payload ?? ""); }
            catch (JsonException) { dataset = null; }
            if (dataset is null) return Reply("InvalidRequest");
            var report = await financialData.ProbeDatasetAsync(dataset, token);
            repository.Audit(caller.Sid, request.RequestId, request.Command, report.Status);
            return Reply("Ok", report);
        }
        if (request.Command=="SaveFinancialDataSettings")
        {
            var edit=JsonSerializer.Deserialize<FinancialDataEdit>(request.Payload??"")??throw new InvalidDataException();
            try
            {
                var saved=financialData.Save(edit);
                repository.Audit(caller.Sid,request.RequestId,request.Command,"Ok");
                return Reply("Ok",saved);
            }
            catch (InvalidDataException) { return Reply("InvalidSettings"); }
        }
        var today=DateOnly.FromDateTime(CRS.Timing.BeijingClock.Now.DateTime);
        var result=await financialData.FetchAsync("settings",new("index","000001.SH",today.AddDays(-10),today),token);
        repository.Audit(caller.Sid,request.RequestId,request.Command,result.Status);
        return Reply("Ok",financialData.Read());
    }
}
