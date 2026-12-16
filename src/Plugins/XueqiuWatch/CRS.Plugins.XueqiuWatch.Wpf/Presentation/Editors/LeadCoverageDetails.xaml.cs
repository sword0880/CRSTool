using System.Windows;
using System.Windows.Controls;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal partial class LeadCoverageDetails : UserControl
{
    internal LeadCoverageDetails() => InitializeComponent();

    internal event Action? ConfigureRequested;

    internal void ShowAuthors(AuthorCoverageRow[] rows)
    {
        Authors.ItemsSource = rows;
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ConfigureAuthors(object sender, RoutedEventArgs e) => ConfigureRequested?.Invoke();
}

internal sealed record AuthorCoverageRow(string Author, DateTimeOffset? LastSucceededAt, string Status, string Tone)
{
    public string SucceededTime => LastSucceededAt?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm") ?? "";
}
