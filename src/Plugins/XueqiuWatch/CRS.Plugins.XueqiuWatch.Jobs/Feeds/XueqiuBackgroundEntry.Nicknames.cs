using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

public sealed partial class XueqiuBackgroundEntry
{
    private sealed partial class Session
    {
        private readonly SemaphoreSlim timelineAccess=new(1);
        private DateTimeOffset nextLookup;
        private sealed class Lease(SemaphoreSlim access):IAsyncDisposable
        {
            public ValueTask DisposeAsync(){access.Release();return ValueTask.CompletedTask;}
        }
        private async Task<Lease> EnterTimelineAsync(CancellationToken token)
        {
            await timelineAccess.WaitAsync(token);
            return new(timelineAccess);
        }

        private async Task<TimelinePage> ReadNamedTimelineAsync(IAuthorTimelineReader reader,string id,int page,bool pending,CancellationToken token)
        {
            var result=await reader.ReadTimelineAsync(id,page,token);
            if(pending && result is {State:"Read",Nickname:{ } nickname})
            {
                await gate.WaitAsync(token);
                try { store?.CompleteNickname(id,nickname); }
                finally {gate.Release();}
            }
            return result;
        }

        public async Task<string> ReadViaJobRouteAsync(string jobId,string payload,System.Net.IWebProxy? proxy,CancellationToken token)
        {
            static string Error(string text)=>WatchProtocol.Encode(new WatchReply(Error:text));
            var request=WatchProtocol.Decode<WatchRequest>(payload);
            if(jobId!=WatchProtocol.LeadJobId || request.Operation!="author-nickname" ||
               request.Filter?.Account is not { } raw) throw new ArgumentException("不支持该资料查询。");
            var id=WatchInput.AccountId(raw);
            if(!await timelineAccess.WaitAsync(0,token))return Error("后台正读取动态，请稍后重试。");
            await using var lease=new Lease(timelineAccess);
            string? cookie;
            await gate.WaitAsync(token);
            try
            {
                if(store==null || store.ReadTimelineBatch()?.ResumeAt>WatchProtocol.BeijingNow ||
                    nextLookup>DateTimeOffset.UtcNow) return Error("来源限速中，请稍后重试。");
                cookie=store.ReadLoginCookie();
                if(string.IsNullOrWhiteSpace(cookie)) return Error("请先在雪球设置中登录。");
            }
            finally {gate.Release();}
            nextLookup=DateTimeOffset.UtcNow.AddSeconds(10);
            await using var api=openOriginalPages?.Invoke(proxy,cookie);
            if(api is not IAuthorTimelineReader reader)return Error("当前后台不支持昵称查询。");
            var page=await reader.ReadTimelineAsync(id,1,token);
            if(page.RetryAfter is { } delay && delay>TimeSpan.FromSeconds(10))
                nextLookup=DateTimeOffset.UtcNow.Add(delay);
            if(page.State=="SessionExpired")return Error("雪球登录已失效。");
            if(page.HttpStatus==429 || page.RetryAfter!=null) return Error("来源限速中，请稍后重试。");
            if(page.State!="Read")return Error("公开资料暂不可用，请检查网络或登录状态。");
            return page.Nickname is { } name ? WatchProtocol.Encode(new WatchReply(Authors:[new(id,name,Active:false)]))
                : Error("未取得匹配的公开昵称，请手填。");
        }
    }
}
