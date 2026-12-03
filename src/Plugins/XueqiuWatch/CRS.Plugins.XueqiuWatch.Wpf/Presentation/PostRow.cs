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
        bool showBodyInline = false)
    {
        this.selectedStockKey = selectedStockKey;
        Author = author;
        Post = post;
        PublishedAt = publishedAt;
        Direction = direction;
        CollectedTime = collectedAt is { } time ? $"抓取于 {BeijingTime(time)}" : "";
        CanReadOriginal = canReadOriginal;
        ShowBodyInline = showBodyInline;
        if (!string.IsNullOrWhiteSpace(excerpt))
            this.excerpt = showBodyInline ? new(excerpt, selectedStockKey, previewLength: 120, previewLines: 3)
                : new(excerpt, selectedStockKey);
        preview = (showBodyInline ? this.excerpt?.Preview() : this.excerpt?.FullText())
            ?? [new("暂无正文，可打开原帖。")];
        // 最近消息默认展开，存档读完前先显示完整的已抓取片段。
        expanded = CanToggleInlineBody;
        ContentRuns = expanded ? this.excerpt?.FullText() ?? preview : preview;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Author { get; }
    internal PostBodyRequest Post { get; }
    internal DateTimeOffset? PublishedAt { get; }
    internal bool CanReadOriginal { get; }
    internal bool ShowBodyInline { get; }
    internal bool HasOriginal => fullText is not null;
    internal bool IsExpanded => expanded;
    internal bool CanToggleInlineBody => ShowBodyInline && (CanReadOriginal || excerpt?.IsLong == true);
    public bool HasLink => Post.Url.Length > 0;
    public string Time => PublishedAt is { } time ? BeijingTime(time) : "发布时间待核对";
    public string Direction { get; }
    public Visibility DirectionVisibility => Direction.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string CollectedTime { get; }
    public Visibility CollectionVisibility => CollectedTime.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<StockPostRun> ContentRuns { get; private set; }
    public Visibility FragmentVisibility => excerpt is not null && (fullText is null || ShowBodyInline && !expanded)
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVisibility => CanToggleInlineBody || !ShowBodyInline && fullText?.IsLong == true
        ? Visibility.Visible : Visibility.Collapsed;
    public string ContentActionHint => CanToggleInlineBody ? "单击展开或收起消息，右键查看原帖选项" : "双击打开原帖，右键查看原帖选项";
    public string ToggleLabel => expanded ? (HasOriginal ? "收起全文" : "收起片段")
        : (CanReadOriginal ? "展开全文" : "展开片段");

    internal bool BeginRead(CancellationToken token)
    {
        if (fullText is not null || requestedToken == token) return false;
        requestedToken = token;
        return true;
    }

    internal void UseOriginal(string text)
    {
        fullText = new StockPostText(text, selectedStockKey);
        if (!ShowBodyInline) preview = fullText.Preview();
        // 读取完成时沿用当前展开状态，避免用户收起后又被自动展开。
        UpdateBodyDisplay();
        Notify(nameof(ToggleVisibility));
    }

    internal void ToggleBody()
    {
        if (ShowBodyInline ? !CanToggleInlineBody : fullText?.IsLong != true) return;
        expanded = !expanded;
        UpdateBodyDisplay();
    }

    private void UpdateBodyDisplay()
    {
        ContentRuns = expanded ? (fullText ?? excerpt)?.FullText() ?? preview : preview;
        Notify(nameof(ContentRuns), nameof(ToggleLabel), nameof(FragmentVisibility));
    }

    private static string BeijingTime(DateTimeOffset time) => time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm");

    private void Notify(params string[] properties)
    {
        foreach (var property in properties) PropertyChanged?.Invoke(this, new(property));
    }
}
