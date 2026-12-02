using System.ComponentModel;
using System.Windows;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal class PostRow : INotifyPropertyChanged
{
    private readonly string selectedStockKey;
    private readonly bool hasExcerpt;
    private StockPostText? fullText;
    private StockPostRun[] preview = [];
    private bool expanded;
    private CancellationToken? requestedToken;

    internal PostRow(string author, PostBodyRequest post, DateTimeOffset? publishedAt, string excerpt,
        string selectedStockKey = "", string direction = "", DateTimeOffset? collectedAt = null, bool canReadOriginal = true)
    {
        this.selectedStockKey = selectedStockKey;
        Author = author;
        Post = post;
        PublishedAt = publishedAt;
        Direction = direction;
        CollectedTime = collectedAt is { } time ? $"抓取于 {BeijingTime(time)}" : "";
        CanReadOriginal = canReadOriginal;
        hasExcerpt = !string.IsNullOrWhiteSpace(excerpt);
        ContentRuns = hasExcerpt ? new StockPostText(excerpt, selectedStockKey).FullText() : [new("暂无正文，可打开原帖。")];
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Author { get; }
    internal PostBodyRequest Post { get; }
    internal DateTimeOffset? PublishedAt { get; }
    internal bool CanReadOriginal { get; }
    public bool HasLink => Post.Url.Length > 0;
    public string Time => PublishedAt is { } time ? BeijingTime(time) : "发布时间待核对";
    public string Direction { get; }
    public Visibility DirectionVisibility => Direction.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string CollectedTime { get; }
    public Visibility CollectionVisibility => CollectedTime.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<StockPostRun> ContentRuns { get; private set; }
    public Visibility FragmentVisibility => fullText is null && hasExcerpt ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVisibility => fullText?.IsLong == true ? Visibility.Visible : Visibility.Collapsed;
    public string ToggleLabel => expanded ? "收起全文" : "展开全文";

    internal bool BeginRead(CancellationToken token)
    {
        if (fullText is not null || requestedToken == token) return false;
        requestedToken = token;
        return true;
    }

    internal void UseOriginal(string text)
    {
        fullText = new StockPostText(text, selectedStockKey);
        preview = fullText.Preview();
        ContentRuns = preview;
        Notify(nameof(ContentRuns), nameof(FragmentVisibility), nameof(ToggleVisibility));
    }

    internal void ToggleBody()
    {
        if (fullText?.IsLong != true) return;
        expanded = !expanded;
        ContentRuns = expanded ? fullText.FullText() : preview;
        Notify(nameof(ContentRuns), nameof(ToggleLabel));
    }

    private static string BeijingTime(DateTimeOffset time) => time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm");

    private void Notify(params string[] properties)
    {
        foreach (var property in properties) PropertyChanged?.Invoke(this, new(property));
    }
}
