using CRS.Common.Net;
using CRS.Worker.Service;
using System.Security.Cryptography;
using System.Net;
using System.Text.Json;
internal static class FinancialDataChecks
{
    public static async Task RunAsync()
    {
        var root=Path.Combine(Path.GetTempPath(),"CRS.FinancialData",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path=Path.Combine(root,"scheduler-config.db");
        var key=RandomNumberGenerator.GetBytes(32);
        const string secret="synthetic-test-credential";
        try
        {
            using(var repo=new EncryptedTaskRepository(path,key))
            {
                Check(!repo.ReadFinancialData().Settings.HasKey);
                var saved=repo.SaveFinancialData(new(true,0,secret));
                Check(saved.Enabled && saved.HasKey && !JsonSerializer.Serialize(saved).Contains(secret));
                try { repo.SaveFinancialData(new(false,0,null)); throw new Exception("Expected revision conflict"); }
                catch(InvalidDataException) {}
                using var sources=new SourceBudgetRegistry(new SqliteSourceBudgetStore(root,key));
                using var http=new HttpClient(new Handler(secret));
                var service=new FinancialDataService(repo,sources,new HithinkFinanceClient(http));
                var reply=await service.FetchAsync("test",new("holders","510300.SH"),default);
                Check(reply.Status=="Ok" && reply.Response is not null && service.Read().LastSuccess is not null);
            }
            Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(secret));
            using(var repo=new EncryptedTaskRepository(path,key))
            {
                Check(repo.ReadFinancialData().Key==secret);
                var previous=repo.ReadFinancialData().Settings.Revision;
                var cleared=repo.SaveFinancialData(new(false,previous,null,true));
                repo.RecordFinancialData(previous,"Connected",DateTimeOffset.Now);
                Check(!cleared.HasKey && repo.ReadFinancialData().Settings.Status=="Disabled");
            }
            Console.WriteLine("PASS encrypted financial settings, masked reads, revision protection, worker HTTP and clearing");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    private static void Check(bool result){if(!result)throw new InvalidOperationException("Financial data assertion failed");}
    private sealed class Handler(string secret):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Check(request.Headers.GetValues("X-api-key").Single()==secret && !request.RequestUri!.ToString().Contains(secret));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("""{"code":0,"data":{}}""")});
        }
    }
}
