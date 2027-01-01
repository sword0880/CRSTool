using System.Diagnostics.Tracing;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Documents.Pdf;
using CRS.Plugins.EquityResearch.Jobs.Sources;
using CRS.Plugins.EquityResearch.Jobs.Storage;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

// 仅在诊断监听开启时发送固定阶段名，进程与时间由事件系统提供。
[EventSource(Name="CRS-EquityResearch-Filings")]
internal sealed class FilingTrace : EventSource
{
    internal static readonly FilingTrace Log = new();

    [Event(1, Level=EventLevel.Informational)]
    public void Stage(string phase)
    {
        if (IsEnabled()) WriteEvent(1,phase);
    }
}

internal static class FilingSync
{
    // 进度通道故障不能被原件处理逻辑误记为下载失败，取消与存储事务仍由原路径处理。
    internal static async Task NotifyAsync(Func<BackgroundProgress,Task> send, BackgroundProgress item, CancellationToken token)
    {
        try { await send(item); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FilingTrace.Log.Stage("ProgressUnavailable");
            token.ThrowIfCancellationRequested();
        }
    }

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
        Func<Action<ResearchStore>,Task> save, CancellationToken token, Func<BackgroundProgress,Task>? report=null)
    {
        int done=0,failed=0,matched=0,different=0,pending=0,alerts=0;
        var started=clock.GetTimestamp();
        int? total=null;
        Task Report(WorkPhase phase,string stage)
        {
            if (report==null || token.IsCancellationRequested) return Task.CompletedTask;
            return NotifyAsync(report,new(stage) { Work=new(phase,done+failed,total,failed) },token);
        }
        await Report(WorkPhase.Claim,"RangeStarted");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (done+failed>0) await Report(WorkPhase.Saved,"SourceParsed");
            bool deferred=false;
            Evidence? card=null;
            DateOnly date=default;
            await save(db=>
            {
                if (db.NextFiling() is not { } next) return;
                // 到时让出执行槽，不领取下一条，避免退出时误标为异常中断。
                if (clock.GetElapsedTime(started)>=TimeSpan.FromMinutes(10))
                {
                    deferred=true;
                    return;
                }
                total=done+failed+db.PendingFilingCount();
                card=db.ReadEvidence(next.Run,next.Code) ?? throw new InvalidDataException();
                date=db.ReadRun(next.Run)!.AsOf;
                FilingTrace.Log.Stage("Claim");
                db.FilingState(next.Run,next.Code,"核实中",true);
            });
            if (deferred)
                return new("RetryDeferred",$"本轮处理 {done} 只，失败 {failed} 只，排雷提示 {alerts} 项。剩余证券待续跑。",TimeSpan.FromSeconds(15));
            if (card is null) break;
            var id=card.RunId;
            var code=card.Code;
            async Task State(string status,bool retry=false,FilingReview? review=null)
            {
                await Report(WorkPhase.Save,"SourceStarted");
                await save(db=>
                {
                    FilingTrace.Log.Stage("Save");
                    db.FilingState(id,code,status,retry,review);
                    FilingTrace.Log.Stage("Saved");
                });
            }
            try
            {
                await Report(WorkPhase.Index,"SourceStarted");
                FilingTrace.Log.Stage("Index");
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
                var gaps=new List<FilingFact>();
                foreach(var source in index)
                {
                    var hash="";
                    try
                    {
                        await Report(WorkPhase.Download,"RequestStarted");
                        FilingTrace.Log.Stage("Download");
                        var pdf=await ReadDocumentAsync(gateway,source.Ticket,token);
                        hash=Convert.ToHexString(SHA256.HashData(pdf));
                        var limit=source.Kind switch { "Annual"=>700,"Distribution"=>5,_=>50 };
                        await Report(WorkPhase.Parse,"ResponseReceived");
                        FilingTrace.Log.Stage("Parse");
                        var pages=PdfTextPages.Read(pdf,token).Take(limit).ToArray();
                        var doc=new FilingDocument(source,hash,pages);
                        if (!FinancialRisk.HasCode(doc,code)) throw new InvalidDataException();
                        documents.Add(doc);
                    }
                    catch(GatewayStopException e) when (e.Status=="RateLimited") {throw;}
                    catch(Exception e) when(e is not OperationCanceledException and not OutOfMemoryException)
                    {
                        gaps.Add(new("原件缺口","待核",hash==""?"下载或摘要验证失败":"未识别证券代码、文字层或文件超限",
                            source.Title,source.Date,source.Url,hash,0,""));
                    }
                }
                if(documents.Count==0) { await State("原件全部不可用，待重试"); failed++; continue; }
                await Report(WorkPhase.Verify,"SourceParsed");
                FilingTrace.Log.Stage("Verify");
                var risks=FinancialRisk.Scan(card,date,documents);
                var financial=FilingVerifier.Verify(card,date,documents.Where(d=>d.Source.Kind is "Annual" or "Distribution" or "Results"));
                FilingFact[] facts=[..risks,..gaps,..financial];
                var agree=financial.Count(f=>f.Result=="一致");
                var conflict=financial.Count(f=>f.Result=="有差异");
                var missing=facts.Count(f=>f.Result=="待核");
                var flagged=risks.Count(f=>f.Result is "重点关注" or "关注");
                alerts+=flagged;
                var status=$"已读 {documents.Count} 份 · 排雷提示 {flagged} · 一致 {agree} · 有差异 {conflict} · 待核 {missing}";
                if (gaps.Count!=0) status+=$" · 原件缺口 {gaps.Count} 份";
                if (!documents.Any(f=>f.Source.Kind=="Annual")) status+=" · 缺年报";
                if (!documents.Any(f=>f.Source.Kind=="Distribution")) status+=" · 缺分派公告";
                var review=new FilingReview(id,code,status,clock.GetUtcNow(),facts);
                token.ThrowIfCancellationRequested();
                await State(status,review:review);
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
        return new(failed==0?"Succeeded":"Failed",$"处理 {done} 只，失败 {failed} 只。排雷提示 {alerts} 项，一致 {matched} 项，有差异 {different} 项，待核 {pending} 项。");
    }
}
