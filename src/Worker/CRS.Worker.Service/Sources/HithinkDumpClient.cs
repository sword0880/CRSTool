using System.Security.Cryptography;

namespace CRS.Worker.Service;

/// <summary>
/// 同花顺全市场文件的预签名链接下载。链接自带授权，请求不能携带同花顺 API Key。
/// 只接受白名单主机、https、443 端口、无用户信息、未过期的链接，禁止重定向。
/// </summary>
public sealed class HithinkDumpClient(HttpMessageHandler? transport = null, IReadOnlySet<string>? hosts = null, TimeProvider? clock = null)
{
    /// <summary>
    /// 只作来源预算的登记键，不会被访问。用保留的 .invalid 顶级域，避免与真实主机混淆。
    /// 实际下载主机由 <see cref="Hosts"/> 列出，共用这一份预算。
    /// </summary>
    public const string BudgetHost = "hithink-dump.budget.invalid";
    public const long MaximumBytes = 2L * 1024 * 1024 * 1024;
    public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 2026-12-30 P0 实测：三个全市场文件接口的预签名链接都指向 o.thsi.cn。
    /// 新增主机必须先实测再写入，不能凭链接内容放行。
    /// </summary>
    public static readonly IReadOnlySet<string> Hosts = new HashSet<string>(["o.thsi.cn"], StringComparer.OrdinalIgnoreCase);

    private static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), MaxConnectionsPerServer = 1
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient client = transport is null ? Shared : new HttpClient(transport, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly IReadOnlySet<string> allowed = hosts ?? Hosts;
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    public sealed record Downloaded(string FileName, string Sha256, long Length);

    /// <summary>检查链接。不通过时返回原因代码，通过时返回 null。</summary>
    public string? Reject(Uri? url, DateTimeOffset? expiresAt)
    {
        if (url is null || !url.IsAbsoluteUri) return "InvalidUrl";
        if (url.Scheme != Uri.UriSchemeHttps || url.Port != 443 || url.UserInfo.Length > 0 || url.Fragment.Length > 0) return "InvalidUrl";
        if (!allowed.Contains(url.IdnHost)) return "HostNotAllowed";
        if (expiresAt is not { } expiry || expiry <= time.GetUtcNow().AddSeconds(15)) return "Expired";
        return null;
    }

    /// <summary>
    /// 流式下载到 directory 下由本方法生成的文件名。先写 .partial，完成后原子改名。
    /// 失败时删除临时文件并抛出 <see cref="HithinkFinanceException"/>。
    /// </summary>
    public async Task<Downloaded> DownloadAsync(Uri url, string directory, CancellationToken token, long maximumBytes = MaximumBytes)
    {
        Directory.CreateDirectory(directory);
        CRS.IO.PhysicalPathGuard.RejectLinks(directory);
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!).AvailableFreeSpace < maximumBytes * 2)
            throw new HithinkFinanceException("磁盘空间不足。", 507);
        var name = Guid.NewGuid().ToString("N") + ".parquet";
        var partial = Path.Combine(directory, name + ".partial");
        var final = Path.Combine(directory, name);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Deadline);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new HithinkFinanceException($"全市场文件 HTTP {(int)response.StatusCode}", (int)response.StatusCode == 403 ? 410 : (int)response.StatusCode);
            if (response.Content.Headers.ContentLength is > 0 and var declared && declared > maximumBytes)
                throw new HithinkFinanceException("全市场文件超过大小上限。", 413);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long length = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(deadline.Token))
            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, deadline.Token)) > 0)
                {
                    length += read;
                    if (length > maximumBytes) throw new HithinkFinanceException("全市场文件超过大小上限。", 413);
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
                }
                await target.FlushAsync(deadline.Token);
                target.Flush(true);
            }
            if (length == 0) throw new HithinkFinanceException("全市场文件为空。", 502);
            File.Move(partial, final);
            return new(name, Convert.ToHexString(hash.GetHashAndReset()), length);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { Delete(partial); throw new HithinkFinanceException("全市场文件下载超时。", 503); }
        catch (HttpRequestException) { Delete(partial); throw new HithinkFinanceException("全市场文件连接失败。", 503); }
        catch (IOException error) when (error is not HithinkFinanceException) { Delete(partial); throw new HithinkFinanceException("全市场文件写入失败。", 503); }
        catch { Delete(partial); throw; }
    }

    /// <summary>删除残留的 .partial 和超过保留期的文件。只处理本类生成的文件名格式。</summary>
    public static int Sweep(string directory, DateTimeOffset now, TimeSpan retention)
    {
        if (!Directory.Exists(directory)) return 0;
        var removed = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            var partial = file.Name.EndsWith(".parquet.partial", StringComparison.Ordinal);
            var stale = file.Name.EndsWith(".parquet", StringComparison.Ordinal) && now - file.LastWriteTimeUtc > retention;
            if (!partial && !stale || file.Name.Length < 32 || !Guid.TryParseExact(file.Name[..32], "N", out _)) continue;
            try { file.Delete(); removed++; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    private static void Delete(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
