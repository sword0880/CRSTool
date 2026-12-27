using System.Buffers;
using System.IO.Compression;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace CRS.Plugins.NationalTeamWatch.Application;

/// <summary>只有显式协商的长区间查询按块翻页。每块独立解码，业务行数与传输游标分开校验。</summary>
public sealed record ResearchRowBlock(int First,int Count,int Total,int Bytes,string Data)
{
    public const string Capability="research-row-blocks-br-v1";
    public const int MaximumRows=50000;
    public const int MaximumSnapshotBytes=2*1024*1024;
    private const int MaximumDecodedBytes=32*1024*1024;
    private const int BlockBytes=256*1024;
    private const int CompressedBytes=24000;
    public static bool Supports(string operation)=>operation is "collection-attempts" or "alert-events" or "industry-pe-report";

    public static string[] Pack<T>(IReadOnlyList<T> source,Func<T,string> serialize,CancellationToken token)
    {
        if(source.Count>MaximumRows)throw new ResearchResultLimitException();
        var result=new List<string>();
        var rawBytes=0;
        var storedBytes=0;
        var buffer=new byte[CompressedBytes];
        for(var first=0;first<source.Count;)
        {
            token.ThrowIfCancellationRequested();
            var rows=new List<string>();
            var size=2;
            while(rows.Count<256 && first+rows.Count<source.Count)
            {
                token.ThrowIfCancellationRequested();
                var row=serialize(source[first+rows.Count]);
                var add=Encoding.UTF8.GetByteCount(row)+(rows.Count==0?0:1);
                if(size+add>BlockBytes)break;
                rows.Add(row);
                size+=add;
            }
            if(rows.Count==0)throw new ResearchResultLimitException();
            Store(first,rows,0,rows.Count);
            first+=rows.Count;
        }
        return result.ToArray();

        void Store(int first,List<string> rows,int offset,int count)
        {
            token.ThrowIfCancellationRequested();
            var bytes=Encoding.UTF8.GetBytes("["+string.Join(',',rows.Skip(offset).Take(count))+"]");
            if(!BrotliEncoder.TryCompress(bytes,buffer,out var written,quality:3,window:18))
            {
                if(count==1)throw new ResearchResultLimitException();
                var left=count/2;
                Store(first,rows,offset,left);
                Store(first+left,rows,offset+left,count-left);
                return;
            }
            // Base64Url 避免外层 JSON 对加号反复转义，保证单块能装入 46 KB 响应。
            var block=new ResearchRowBlock(first,count,source.Count,bytes.Length,Base64Url.EncodeToString(buffer.AsSpan(0,written)));
            var json=JsonSerializer.Serialize(block);
            rawBytes+=bytes.Length;
            storedBytes+=Encoding.UTF8.GetByteCount(json);
            if(rawBytes>MaximumDecodedBytes||storedBytes>MaximumSnapshotBytes)throw new ResearchResultLimitException();
            result.Add(json);
        }
    }

    public static List<T> Unpack<T>(IReadOnlyList<ResearchRowBlock> blocks,CancellationToken token)
    {
        var result=new List<T>();
        if(blocks.Count==0)return result;
        var total=blocks[0]?.Total??0;
        var bytes=0;
        var stored=0;
        foreach(var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            if(block is null||total is <1 or >MaximumRows||block.Total!=total||block.First!=result.Count||
                block.Count is <1 or >256||block.Count>total-result.Count||block.Bytes is <2 or >BlockBytes||
                string.IsNullOrEmpty(block.Data)||block.Data.Length>32000||
                (stored+=block.Data.Length)>MaximumSnapshotBytes||(bytes+=block.Bytes)>MaximumDecodedBytes)
                throw new InvalidDataException("研究数据块不连续或超过限额。");
            var raw=new byte[block.Bytes];
            var compressed=Base64Url.DecodeFromChars(block.Data);
            using var decoder=new BrotliDecoder();
            if(decoder.Decompress(compressed,raw,out var consumed,out var written)!=OperationStatus.Done||
                written!=raw.Length||consumed!=compressed.Length)
                throw new InvalidDataException("研究数据块长度不符。");
            var items=JsonSerializer.Deserialize<List<T>>(raw);
            if(items is null||items.Count!=block.Count||items.Any(x=>x is null))throw new InvalidDataException("研究数据块行数不符。");
            result.AddRange(items);
        }
        if(result.Count!=total)throw new InvalidDataException("研究结果不完整。");
        return result;
    }
}

public sealed class ResearchResultLimitException():Exception("查询结果超过安全限额，请缩小日期区间或增加筛选条件。");
