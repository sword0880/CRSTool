using System.ComponentModel;
using System.Windows;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal class PostRow : INotifyPropertyChanged
{
    private readonly string selectedStockKey;
    private readonly StockPostText? excerpt;
    private StockPostText? fullText;
    private StockPostRun[] preview = [];
    private bool expanded;
    private CancellationToken? requestedToken;

    internal PostRow(string author, PostBodyRequest post, DateTimeOffset? publishedAt, string excerpt,
        string selectedStockKey = "", string direction = "", DateTimeOffset? collectedAt = null, bool canReadOriginal = true,
        bool readBodyOnDemand = false)
    {
        this.selectedStockKey = selectedStockKey;
        Author = author;
        Post = post;
        PublishedAt = publishedAt;
        Direction = direction;
        CollectedTime = collectedAt is { } time ? $"抓取于 {BeijingTime(time)}" : "";
        CanReadOriginal = canReadOriginal;
        ReadBodyOnDemand = readBodyOnDemand;
        if (!string.IsNullOrWhiteSpace(excerpt))
            this.excerpt = readBodyOnDemand ? new(excerpt, selectedStockKey, previewLength: 120, previewLines: 3)
                : new(excerpt, selectedStockKey);
        preview = (readBodyOnDemand ? this.excerpt?.Preview() : this.excerpt?.FullText())
            ?? [new("暂无正文，可打开原帖。")];
        ContentRuns = preview;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Author { get; }
    internal PostBodyRequest Post { get; }
    internal DateTimeOffset? PublishedAt { get; }
    internal bool CanReadOriginal { get; }
    internal bool ReadBodyOnDemand { get; }
    internal bool HasOriginal => fullText is not null;
    internal bool IsExpanded => expanded;
    internal bool CanToggleInlineBody => ReadBodyOnDemand && (CanReadOriginal || excerpt?.IsLong == true);
    public bool HasLink => Post.Url.Length > 0;
    public string Time => PublishedAt is { } time ? BeijingTime(time) : "发布时间待核对";
    public string Direction { get; }
    public Visibility DirectionVisibility => Direction.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string CollectedTime { get; }
    public Visibility CollectionVisibility => CollectedTime.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<StockPostRun> ContentRuns { get; private set; }
    public Visibility FragmentVisibility => excerpt is not null && (fullText is null || ReadBodyOnDemand && !expanded)
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVisibility => CanToggleInlineBody || !ReadBodyOnDemand && fullText?.IsLong == true
        ? Visibility.Visible : Visibility.Collapsed;
    public string ContentActionHint => CanToggleInlineBody ? "单击展开或收起消息，右键查看原帖选项" : "双击打开原帖，右键查看原帖选项";
    public string ToggleLabel => (expanded ? "收起" : "展开") + (CanReadOriginal ? "全文" : "片段");

    internal bool BeginRead(CancellationToken token)
    {
        if (fullText is not null || requestedToken == token) return false;
        requestedToken = token;
        return true;
    }

    internal void UseOriginal(string text)
    {
        fullText = new StockPostText(text, selectedStockKey);
        if (ReadBodyOnDemand) return;
        preview = fullText.Preview();
        ContentRuns = preview;
        Notify(nameof(ContentRuns), nameof(FragmentVisibility), nameof(ToggleVisibility));
    }

    internal void ToggleBody()
    {
        var body = fullText ?? (ReadBodyOnDemand ? excerpt : null);
        if (body is null || !CanToggleInlineBody && !body.IsLong) return;
        expanded = !expanded;
        ContentRuns = expanded ? body.FullText() : preview;
        Notify(nameof(ContentRuns), nameof(ToggleLabel), nameof(FragmentVisibility));
    }

    private static string BeijingTime(DateTimeOffset time) => time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm");

    private void Notify(params string[] properties)
    {
        foreach (var property in properties) PropertyChanged?.Invoke(this, new(property));
    }
}
