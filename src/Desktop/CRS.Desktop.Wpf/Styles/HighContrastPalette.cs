using System.ComponentModel;
using System.Windows;

namespace CRS.DesktopClient.Styles;

/// <summary>只在系统高对比度开启时覆盖共享画刷。关闭时直接回落到原调色板。</summary>
public sealed class HighContrastPalette : ResourceDictionary
{
    public HighContrastPalette()
    {
        Apply(SystemParameters.HighContrast);
        if (System.Windows.Application.Current is not { } app) return;
        SystemParameters.StaticPropertyChanged += OnSettingChanged;
        app.Exit += (_, _) => SystemParameters.StaticPropertyChanged -= OnSettingChanged;
    }

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SystemParameters.HighContrast) or null or "")
            Apply(SystemParameters.HighContrast);
    }

    internal void Apply(bool enabled)
    {
        Clear();
        if (!enabled) return;
        foreach (var role in new[] { "Canvas", "Surface", "SurfaceAlt", "HoverSurface", "AccentSoft",
            "AccentPale", "StatusInfoSurface", "StatusSuccessSurface", "StatusErrorSurface", "StatusWarningSurface" })
            this[$"Brand{role}Brush"] = SystemColors.WindowBrush;
        foreach (var role in new[] { "TextPrimary", "TextSecondary", "TextHint", "TextMuted", "AccentDark",
            "StatusError", "StatusSuccess", "StatusWarning", "StatusInfo", "Gain", "Loss", "Portfolio",
            "Benchmark", "Border", "BorderStrong", "BorderSubtle", "ScrollThumb", "MenuHoverBorder" })
            this[$"Brand{role}Brush"] = SystemColors.WindowTextBrush;
        this["BrandAccentBrush"] = SystemColors.HighlightBrush;
        this["BrandWorkspaceActionBrush"] = SystemColors.HighlightBrush;
        this["BrandWorkspacePressedBrush"] = SystemColors.HighlightBrush;
        this["BrandWorkspaceSelectionBrush"] = SystemColors.HighlightBrush;
        this["BrandWorkspaceTagBrush"] = SystemColors.WindowBrush;
        this["BrandWorkspaceLabelBrush"] = SystemColors.WindowTextBrush;
        this["BrandSelectionTextBrush"] = SystemColors.HighlightTextBrush;
        this["BrandOnAccentBrush"] = SystemColors.HighlightTextBrush;
        this["BrandPressedSurfaceBrush"] = SystemColors.HighlightBrush;
        this["StockPostHighlightBrush"] = SystemColors.WindowBrush;
    }
}
