using System.IO;
using System.Security.Cryptography;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed partial class WorkerWatchClient
{
    /// <summary>读取已抓取的正文。<paramref name="prefetch"/> 为 true 时按后台预读调度，给用户操作让路。</summary>
    internal async Task<PostBodyDocument?> ReadPostBodyAsync(PostBodyRequest post, CancellationToken token, bool prefetch = false)
    {
        Task<WatchReply> Ask(WatchRequest request) =>
            prefetch ? AskInBackgroundAsync(request, token) : AskAsync(request, token);
        var info = (await Ask(new("post-body-info", Body: post))).Body;
        if (info is null) return null;
        if (info.Length is < 1 or > PostBody.MaximumBytes || info.Revision <= 0)
            throw new InvalidDataException("收到无效的正文信息。");

        var bytes = new byte[info.Length];
        for (var offset = 0; offset < bytes.Length;)
        {
            var request = post with { Revision = info.Revision, Offset = offset };
            var chunk = (await Ask(new("post-body-read", Body: request))).BodyBytes;
            var expected = Math.Min(PostBody.ReadChunkBytes, bytes.Length - offset);
            if (chunk is null || chunk.Length != expected) throw new InvalidDataException("正文读取不完整。");
            chunk.CopyTo(bytes, offset);
            offset += chunk.Length;
        }
        if (Convert.ToHexString(SHA256.HashData(bytes)) != info.Sha256)
            throw new InvalidDataException("正文读取校验失败。");
        return new(info, PostBody.Decode(bytes));
    }
}

internal sealed record PostBodyDocument(PostBodyInfo Info, string Text);
