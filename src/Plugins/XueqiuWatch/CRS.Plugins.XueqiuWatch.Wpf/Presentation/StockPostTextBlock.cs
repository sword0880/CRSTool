using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public sealed class StockPostTextBlock : TextBlock
{
    public static readonly DependencyProperty RunsProperty = DependencyProperty.Register(
        nameof(Runs), typeof(IReadOnlyList<StockPostRun>), typeof(StockPostTextBlock),
        new PropertyMetadata(null, OnRunsChanged));

    public IReadOnlyList<StockPostRun>? Runs
    {
        get => (IReadOnlyList<StockPostRun>?)GetValue(RunsProperty);
        set => SetValue(RunsProperty, value);
    }

    public StockPostTextBlock() => Loaded += (_, _) => UpdateInlines();

    private static void OnRunsChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is StockPostTextBlock { IsLoaded: true } block) block.UpdateInlines();
    }

    private void UpdateInlines()
    {
        Inlines.Clear();
        if (Runs is not { } runs) return;
        foreach (var segment in runs)
        {
            var run = new Run(segment.Text);
            if (segment.IsStock) run.SetResourceReference(TextElement.BackgroundProperty, "StockPostHighlightBrush");
            if (segment.IsSelectedStock) run.FontWeight = FontWeights.SemiBold;
            Inlines.Add(run);
        }
    }
}
