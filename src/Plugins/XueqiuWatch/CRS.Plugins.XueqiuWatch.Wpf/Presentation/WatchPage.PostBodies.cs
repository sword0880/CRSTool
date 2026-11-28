using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class WatchPage
{
    private readonly SemaphoreSlim postBodyReads = new(1);
    private CancellationTokenSource? postBodyPage;

    private void CancelPostBodyReads()
    {
        postBodyPage?.Cancel();
        postBodyPage?.Dispose();
        postBodyPage = null;
    }

    private void PostRowLoaded(object sender, RoutedEventArgs e) => ReadVisiblePost(sender);

    private void PostRowChanged(object sender, DependencyPropertyChangedEventArgs e) => ReadVisiblePost(sender);

    private async void ReadVisiblePost(object sender)
    {
        if (lifetime.IsCancellationRequested || sender is not FrameworkElement { IsLoaded: true, DataContext: MentionRow { HasLink: true } row })
            return;

        postBodyPage ??= CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = postBodyPage.Token;
        if (!row.BeginRead(token)) return;

        try
        {
            await postBodyReads.WaitAsync(token);
            try
            {
                var document = await client.ReadPostBodyAsync(row.Post, token);
                if (document is not null && !token.IsCancellationRequested) row.UseOriginal(document.Text);
            }
            finally { postBodyReads.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or IOException or JsonException or
            InvalidOperationException or BackgroundServiceException or UnauthorizedAccessException)
        {
            // The indexed excerpt remains readable if the archived body is missing or cannot be verified.
        }
    }

    private void TogglePostBody(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MentionRow row }) row.ToggleBody();
    }

    private sealed class MentionRow : SourceRow, INotifyPropertyChanged
    {
        private readonly string selectedKey;
        private StockPostText? fullText;
        private StockPostRun[] preview;
        private bool expanded;
        private CancellationToken? requestedToken;

        internal MentionRow(StockMention mention, string author, string selectedKey)
            : base(author, new(mention.Account, mention.Url), mention.PublishedAt)
        {
            this.selectedKey = selectedKey;
            Direction = mention.RecordedStance switch
            {
                Stance.Bullish => "看多",
                Stance.Bearish => "看空",
                Stance.Neutral => "中性",
                _ => "原帖提及"
            };
            preview = new StockPostText(mention.Excerpt, selectedKey).FullText();
            ContentRuns = preview;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public string Direction { get; }
        public IReadOnlyList<StockPostRun> ContentRuns { get; private set; }
        public Visibility FragmentVisibility => fullText is null ? Visibility.Visible : Visibility.Collapsed;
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
            fullText = new StockPostText(text, selectedKey);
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

        private void Notify(params string[] properties)
        {
            foreach (var property in properties) PropertyChanged?.Invoke(this, new(property));
        }
    }
}
