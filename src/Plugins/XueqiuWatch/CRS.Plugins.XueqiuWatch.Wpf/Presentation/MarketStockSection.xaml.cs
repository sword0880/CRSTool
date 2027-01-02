using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class MarketStockSection : UserControl
{
    public static readonly DependencyProperty CanHideStocksProperty = DependencyProperty.Register(
        nameof(CanHideStocks), typeof(bool), typeof(MarketStockSection));

    private ObservableCollection<StockSummary> stocks = [];
    private bool replacingStocks;

    public bool CanHideStocks
    {
        get => (bool)GetValue(CanHideStocksProperty);
        private set => SetValue(CanHideStocksProperty, value);
    }

    internal string Market { get; init; } = "";
    internal string? SelectedKey => (Stocks.SelectedItem as StockSummary)?.Security.Key;
    internal int SelectedIndex => Stocks.SelectedIndex;
    internal int LoadedCount { get; private set; }
    internal event Action? MoreRequested;
    internal event Action<StockSummary>? StockSelected;
    internal event Action<Security>? StockHidden;

    public MarketStockSection()
    {
        InitializeComponent();
        Stocks.ItemsSource = stocks;
    }

    internal void ShowStocks(IEnumerable<StockSummary> rows, int consumed, WatchOverview overview, StockSummary? selection)
    {
        replacingStocks = true;
        try
        {
            // 一次切换首屏数据源，避免为每一行触发集合通知。追加页仍保留滚动位置。
            var firstPage = LoadedCount == 0;
            stocks = new ObservableCollection<StockSummary>(rows);
            Stocks.ItemsSource = stocks;
            LoadedCount = consumed;
            CanHideStocks = overview.StockVisibilitySupported;
            Stocks.SelectedItem = selection;
            if (selection is not null && (!firstPage || Stocks.SelectedIndex > 0)) Stocks.ScrollIntoView(selection);
            UpdateListState(overview.StockCount);
        }
        finally { replacingStocks = false; }
    }

    internal void AppendStocks(WatchOverview overview)
    {
        var keys = stocks.Select(stock => stock.Security.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var stock in overview.Stocks)
            if (keys.Add(stock.Security.Key)) stocks.Add(stock);
        LoadedCount += overview.Stocks.Length;
        UpdateListState(overview.StockCount);
    }

    private void UpdateListState(int total)
    {
        EmptyMessage.Visibility = stocks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreButton.Visibility = LoadedCount < total ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StockChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!replacingStocks && Stocks.SelectedItem is StockSummary stock) StockSelected?.Invoke(stock);
    }

    private void LoadMore(object sender, RoutedEventArgs e) => MoreRequested?.Invoke();

    private void HideStock(object sender, RoutedEventArgs e)
    {
        // 右键菜单可能比当前批次存活更久，刷新后不能对旧行发出隐藏请求。
        if (CanHideStocks && sender is MenuItem { DataContext: StockSummary stock } &&
            stocks.Any(item => ReferenceEquals(item, stock))) StockHidden?.Invoke(stock.Security);
    }
}
