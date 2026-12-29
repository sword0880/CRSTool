using System.Collections;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class PostList : ListBox
{
    private readonly SemaphoreSlim bodyReads = new(1);
    private WorkerWatchClient? client;
    private Func<Func<Task>, Task>? withFeedback;
    private CancellationToken lifetime;
    private CancellationTokenSource? readPage;

    internal ContextMenu PostMenu => (ContextMenu)Resources["PostMenu"];

    public PostList()
    {
        InitializeComponent();
        Unloaded += (_, _) => CancelReads();
    }

    internal void Configure(WorkerWatchClient watchClient, CancellationToken token, Func<Func<Task>, Task> feedback)
    {
        client = watchClient;
        lifetime = token;
        withFeedback = feedback;
    }

    internal void ShowRows(IEnumerable? rows)
    {
        CancelReads();
        ItemsSource = rows;
    }

    private void CancelReads()
    {
        readPage?.Cancel();
        readPage?.Dispose();
        readPage = null;
    }

    private void PostRowLoaded(object sender, RoutedEventArgs e) => ReadVisiblePost(sender);

    private void PostRowChanged(object sender, DependencyPropertyChangedEventArgs e) => ReadVisiblePost(sender);

    private async void ReadVisiblePost(object sender)
    {
        if (client is not { } watchClient || lifetime.IsCancellationRequested ||
            sender is not FrameworkElement
            { IsLoaded: true, DataContext: PostRow { HasLink: true, CanReadOriginal: true } row }) return;

        readPage ??= CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = readPage.Token;
        if (!row.BeginRead(token)) return;

        try { await ReadOriginalAsync(watchClient, row, token, prefetch: true); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or JsonException or
            InvalidOperationException or BackgroundServiceException or UnauthorizedAccessException)
        {
            // 存档读取或校验失败时保留已抓取片段，用户可手动重试。
        }
    }

    private async Task<bool> ReadOriginalAsync(WorkerWatchClient watchClient, PostRow row, CancellationToken token,
        bool prefetch = false)
    {
        // 自动预读逐行排队并给用户操作让路。手动展开不排在预读队列后面，直接按前台请求读取。
        if (!prefetch) return await ReadNowAsync();
        await bodyReads.WaitAsync(token);
        try { return await ReadNowAsync(); }
        finally { bodyReads.Release(); }

        async Task<bool> ReadNowAsync()
        {
            if (row.HasOriginal) return true;
            var document = await watchClient.ReadPostBodyAsync(row.Post, token, prefetch);
            token.ThrowIfCancellationRequested();
            if (document is null) return false;
            // 预读与手动展开可能先后读完同一行，只采用先到的结果。
            if (!row.HasOriginal) row.UseOriginal(document.Text);
            return true;
        }
    }

    private async void TogglePostBody(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PostRow row }) await ToggleBodyAsync(row);
    }

    private async void OpenPostFromMenu(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: PostRow { HasLink: true } row }) await OpenWithFeedbackAsync(row);
    }

    private async void ShowPostBody(object sender, RoutedEventArgs e)
    {
        if (client is null || withFeedback is null || sender is not MenuItem { DataContext: PostRow { HasLink: true } row }) return;
        if (row.ShowBodyInline)
            await ToggleBodyAsync(row, expandOnly: true);
        else
            await withFeedback(() => PostBodyViewer.OpenAsync(Window.GetWindow(this), client, row.Post, row.PublishedAt, lifetime));
    }

    private async void ContentMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBlock { DataContext: PostRow { HasLink: true } row } content) return;
        if (row.CanToggleInlineBody && e.ClickCount == 1)
        {
            e.Handled = true;
            content.Focus();
            await ToggleBodyAsync(row);
        }
        else if (e.ClickCount == 2 && !row.CanToggleInlineBody)
        {
            e.Handled = true;
            await OpenWithFeedbackAsync(row);
        }
    }

    private async void ContentKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBlock { DataContext: PostRow { HasLink: true } row }) return;
        if (row.CanToggleInlineBody && e.Key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            if (!e.IsRepeat) await ToggleBodyAsync(row);
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!e.IsRepeat) await OpenWithFeedbackAsync(row);
        }
    }

    private Task ToggleBodyAsync(PostRow row, bool expandOnly = false)
    {
        if (!row.ShowBodyInline)
        {
            row.ToggleBody();
            return Task.CompletedTask;
        }
        if (!row.CanToggleInlineBody)
            return withFeedback?.Invoke(() => throw new ArgumentException("暂无已获取的全文。")) ?? Task.CompletedTask;
        if (!expandOnly || !row.IsExpanded)
        {
            row.ToggleBody();
            if (ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item) item.BringIntoView(new Rect(0, 0, 1, 1));
        }
        if (!row.IsExpanded || !row.CanReadOriginal || row.HasOriginal || client is not { } watchClient || withFeedback is null)
            return Task.CompletedTask;
        return withFeedback(async () =>
        {
            if (!await ReadOriginalAsync(watchClient, row, lifetime))
                throw new ArgumentException("暂时无法读取已抓取的全文，请稍后重试。");
        });
    }

    private Task OpenWithFeedbackAsync(PostRow row)
    {
        if (client is not { } watchClient) return Task.CompletedTask;
        // 先在反馈范围内校验链接，再在范围外打开模态浏览器。
        // 否则操作耗时会包含用户阅读原帖的全部时间，慢操作日志无法反映真实加载耗时。
        var url = "";
        var checking = withFeedback?.Invoke(() =>
        {
            url = WatchInput.SourceLink(row.Post.Url);
            if (url.Length == 0) throw new ArgumentException("该帖子没有可打开的原帖链接。");
            return Task.CompletedTask;
        }) ?? Task.CompletedTask;
        return OpenAfterAsync(checking);

        async Task OpenAfterAsync(Task check)
        {
            await check;
            if (url.Length > 0 && !lifetime.IsCancellationRequested && IsLoaded)
                PostBrowser.Open(Window.GetWindow(this), url, watchClient, lifetime);
        }
    }
}
