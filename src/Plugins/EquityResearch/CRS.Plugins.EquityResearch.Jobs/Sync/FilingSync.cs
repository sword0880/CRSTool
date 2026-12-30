using System.Security.Cryptography;
using System.Text.Json;
using CRS.Documents.Pdf;
using CRS.Plugins.EquityResearch.Jobs.Sources;
using CRS.Plugins.EquityResearch.Jobs.Storage;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

internal static class FilingSync
{
    internal static async Task<byte[]> ReadDocumentAsync(ResearchGateway gateway,string ticket,CancellationToken token)
    {
        byte[]? pdf=null,hash=null;
        int offset=0;
        do
        {
            var block=await gateway.FetchAsync(new(1,"filing-pages",[],Offset:offset,Tag:ticket),token);
            if(block is not { Length: >36 and <=64036 }) throw new InvalidDataException();
            var length=System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(block);
            if(length is <5 or >40*1024*1024 || block.Length-36!=Math.Min(64000,length-offset)) throw new InvalidDataException();
            pdf??=new byte[length];
            hash??=block[4..36];
            if(pdf.Length!=length || !block.AsSpan(4,32).SequenceEqual(hash)) throw new InvalidDataException();
            Buffer.BlockCopy(block,36,pdf,offset,block.Length-36);
            offset+=block.Length-36;
        } while(offset<pdf.Length);
        if(!SHA256.HashData(pdf).AsSpan().SequenceEqual(hash)) throw new InvalidDataException();
        return pdf;
    }

    public static async Task<BackgroundJobResult> RunAsync(ResearchGateway gateway, TimeProvider clock,
        Func<Action<ResearchStore>,Task> save, CancellationToken token)
    {
        int done=0,failed=0,matched=0,different=0,pending=0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Evidence? card=null;
            DateOnly date=default;
            await save(db=>
            {
                if (db.NextFiling() is not { } next) return;
                card=db.ReadEvidence(next.Run,next.Code) ?? throw new InvalidDataException();
                date=db.ReadRun(next.Run)!.AsOf;
                db.FilingState(next.Run,next.Code,"核实中",true);
            });
            if (card is null) break;
            var id=card.RunId;
            var code=card.Code;
            Task State(string status,bool retry=false) => save(db=>db.FilingState(id,code,status,retry));
            try
            {
                var bytes=await gateway.FetchAsync(new(1,"filings",[code],Period:ResearchStore.Text(date)),token);
                var index=bytes is null ? null : JsonSerializer.Deserialize<FilingSource[]>(bytes);
                if(index is null || index.Length>32 || index.Any(x=>x.Date>date || x.Date<=date.AddYears(-1)))
                    throw new InvalidDataException();
                if(index.Length==0)
                {
                    await State("近一年未检索到对应披露，待核");
                    pending++;done++;continue;
                }
                var documents=new List<FilingDocument>();
                foreach(var source in index)
                {
                    var pdf=await ReadDocumentAsync(gateway,source.Ticket,token);
                    var hash=Convert.ToHexString(SHA256.HashData(pdf));
                    // 年报取前 50 页的财务概要，股息表与实施公告取前 5 页。
                    var pages=PdfTextPages.Read(pdf,token).Take(source.Kind=="Distribution"?5:50).ToArray();
                    documents.Add(new(source,hash,pages));
                }
                var facts=FilingVerifier.Verify(card,date,documents);
                var agree=facts.Count(f=>f.Result=="一致");
                var conflict=facts.Count(f=>f.Result=="有差异");
                var missing=facts.Length-agree-conflict;
                var status=$"已读 {documents.Count} 份 · 一致 {agree} · 有差异 {conflict} · 待核 {missing}";
                if (!index.Any(f=>f.Kind=="Annual")) status+=" · 未找到年报";
                if (!index.Any(f=>f.Kind=="Distribution")) status+=" · 未找到分派公告";
                var review=new FilingReview(id,code,status,clock.GetUtcNow(),facts);
                token.ThrowIfCancellationRequested();
                await save(db=>db.FilingState(id,code,status,false,review));
                done++;matched+=agree;different+=conflict;pending+=missing;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await State("已暂停，重新运行可继续",true);
                throw;
            }
            catch (GatewayStopException e) when (e.Status=="RateLimited")
            {
                await State("来源限流，等待重试",true);
                return new("RetryDeferred",$"已处理 {done} 只，{code} 处限流，待续跑。",TimeSpan.FromMinutes(30));
            }
            catch (Exception e) when (e is not OutOfMemoryException and not Microsoft.Data.Sqlite.SqliteException)
            {
                failed++;
                await State(e is GatewayStopException error ? "披露来源不可用 · "+error.Status : "目录或原件校验、解析失败，待核");
            }
        }
        return new(failed==0?"Succeeded":"Failed",$"处理 {done} 只，失败 {failed} 只。一致 {matched} 项，有差异 {different} 项，待核 {pending} 项。");
    }
}
