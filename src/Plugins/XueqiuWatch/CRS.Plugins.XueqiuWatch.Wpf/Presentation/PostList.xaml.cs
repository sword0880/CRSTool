using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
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
        if (client is null || lifetime.IsCancellationRequested ||
            sender is not FrameworkElement { IsLoaded: true, DataContext: PostRow { HasLink: true, CanReadOriginal: true } row }) return;

        readPage ??= CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = readPage.Token;
        if (!row.BeginRead(token)) return;

        try
        {
            await bodyReads.WaitAsync(token);
            try
            {
                var document = await client.ReadPostBodyAsync(row.Post, token);
                if (document is not null && !token.IsCancellationRequested) row.UseOriginal(document.Text);
            }
            finally { bodyReads.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or IOException or JsonException or
            InvalidOperationException or BackgroundServiceException or UnauthorizedAccessException)
        {
            // Keep the excerpt available when the archived body cannot be read or verified.
        }
    }

    private void TogglePostBody(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PostRow row }) row.ToggleBody();
    }

    private async void OpenPostFromMenu(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: PostRow { HasLink: true } row }) await OpenWithFeedbackAsync(row);
    }

    private async void ShowPostBody(object sender, RoutedEventArgs e)
    {
        if (client is not null && withFeedback is not null && sender is MenuItem { DataContext: PostRow { HasLink: true } row })
            await withFeedback(() => PostBodyViewer.OpenAsync(Window.GetWindow(this), client, row.Post, row.PublishedAt, lifetime));
    }

    private async void ContentMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is TextBlock { DataContext: PostRow { HasLink: true } row })
        {
            e.Handled = true;
            await OpenWithFeedbackAsync(row);
        }
    }

    private async void ContentKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBlock { DataContext: PostRow { HasLink: true } row })
        {
            e.Handled = true;
            if (!e.IsRepeat) await OpenWithFeedbackAsync(row);
        }
    }

    private Task OpenWithFeedbackAsync(PostRow row) => withFeedback?.Invoke(() =>
    {
        OpenOriginal(row);
        return Task.CompletedTask;
    }) ?? Task.CompletedTask;

    internal static void OpenOriginal(PostRow row)
    {
        try { Process.Start(new ProcessStartInfo(WatchInput.SourceLink(row.Post.Url)) { UseShellExecute = true }); }
        catch (Exception error) when (error is ArgumentException or Win32Exception)
        { throw new ArgumentException("无法打开雪球原帖，请检查浏览器或链接。", error); }
    }
}
