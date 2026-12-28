using CRS.Application.Abstractions;

namespace CRS.Infrastructure;

/// <summary>只在解锁会话中解密搜索，不在外部数据库保留可检索的正文、标题或模型名。</summary>
internal sealed class WorkspaceChatHistory(WorkspaceStore store) : IAiChatHistory
{
    private const string Area = "assistant";
    private sealed record Header(string Provider, string Model, string Title, DateTimeOffset Updated, int ImageBytes);

    public Task<IReadOnlyList<AiChatSummary>> SearchAsync(string query, CancellationToken token) =>
        store.Run<IReadOnlyList<AiChatSummary>>(Area, tx =>
        {
            var summaries = new List<AiChatSummary>();
            var text = query.Trim();
            foreach (var key in tx.Keys().Where(k => k.Length == 32))
            {
                var (revision, header) = tx.Get<Header>(key);
                if (header is null || !Guid.TryParseExact(key, "N", out var id)) throw new CrsException("会话索引无效。");
                if (text.Length == 0 || Entries(tx, key, revision).Any(e =>
                    e.Question.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                    e.Answer.Contains(text, StringComparison.OrdinalIgnoreCase)))
                    summaries.Add(new(id, header.Title, header.Updated, header.Model));
            }
            return summaries.OrderByDescending(s => s.UpdatedAt).ThenByDescending(s => s.Id).Take(100).ToArray();
        }, token);

    private static IEnumerable<AiChatEntry> Entries(WorkspaceStore.Records tx, string key, long revision)
    {
        if (revision is < 1 or > 100) throw new CrsException("会话版本无效。");
        for (var index = 1; index <= revision; index++)
            yield return tx.Get<AiChatEntry>($"{key}.{index}").Value ?? throw new CrsException("会话记录不完整。");
    }

    public Task<AiChatConversation?> ReadAsync(Guid id, CancellationToken token) =>
        store.Run<AiChatConversation?>(Area, tx =>
        {
            var key = id.ToString("N");
            var (revision, header) = tx.Get<Header>(key);
            return header is null ? null : new(id, header.Provider, header.Model, revision, Entries(tx, key, revision).ToArray());
        }, token);

    public Task<long> AppendAsync(Guid id, string provider, string model, long revision, AiChatEntry entry, CancellationToken token) =>
        store.Run(Area, tx =>
        {
            if (id == Guid.Empty || revision is < 0 or >= 100 || entry.Question.Length is < 1 or > 4000 ||
                entry.Answer.Length is < 1 or > 65536 || entry.Screenshot?.Length > 1024 * 1024)
                throw new CrsException("本次聊天已达到保存上限，请新建会话。");
            var key = id.ToString("N");
            var (current, header) = tx.Get<Header>(key);
            if (current != revision || header is not null && (header.Provider != provider || header.Model != model))
                throw new CrsException("聊天记录已在其他窗口修改，请重新打开。");
            var bytes = (header?.ImageBytes ?? 0) + (entry.Screenshot?.Length ?? 0);
            if (bytes > 12 * 1024 * 1024) throw new CrsException("此会话保留的截图已达上限，请新建会话。");
            var text = string.Join(" ", entry.Question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var next = tx.Put(key, revision, new Header(provider, model, header?.Title ?? text[..Math.Min(60,text.Length)],
                DateTimeOffset.UtcNow, bytes));
            tx.Put($"{key}.{next}", 0, entry);
            return next;
        }, token);

    public Task DeleteAsync(Guid id, CancellationToken token) => store.Run(Area, tx =>
    {
        var key = id.ToString("N");
        var (revision, header) = tx.Get<Header>(key);
        if (header is null) return false;
        tx.Delete(key, revision);
        for (var index = 1; index <= revision; index++) tx.Delete($"{key}.{index}", 1);
        return true;
    }, token);
}
