using SkiaSharp;

namespace CRS.Documents.Pdf;

/// <summary>为文档选择可嵌入的中文字体。Linux 可直接读取运维指定的字体文件。</summary>
internal static class PdfChineseTypeface
{
    private const string FontFileVariable = "CRS_PDF_FONT_FILE";
    private const string LinuxDefaultFamily = "WenQuanYi Zen Hei";
    private const string LinuxDefaultFile = "/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc";

    internal static SKTypeface Open()
    {
        if (!OperatingSystem.IsLinux())
            return SKFontManager.Default.MatchFamily("Microsoft YaHei")
                ?? throw new InvalidDataException("缺少 Microsoft YaHei 中文字体，无法生成 PDF。");

        var path = Environment.GetEnvironmentVariable(FontFileVariable);
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (!Path.IsPathFullyQualified(path))
                throw new InvalidDataException($"{FontFileVariable} 需要中文字体文件的绝对路径。");
            return RequireChinese(SKTypeface.FromFile(path))
                ?? throw new InvalidDataException($"{FontFileVariable} 指定的字体无法加载或缺少中文字形。");
        }

        // 文泉驿通过中文原字回读验证。系统匹配排除 Fontconfig 自动替换的其他字体。
        var systemFont = SKFontManager.Default.MatchFamily(LinuxDefaultFamily);
        if (systemFont is not null)
        {
            if (string.Equals(systemFont.FamilyName, LinuxDefaultFamily, StringComparison.OrdinalIgnoreCase))
            {
                var chinese = RequireChinese(systemFont);
                if (chinese is not null) return chinese;
            }
            else systemFont.Dispose();
        }
        // 无 Fontconfig 的原生包可直接加载系统字体文件。
        if (File.Exists(LinuxDefaultFile))
        {
            var chinese = RequireChinese(SKTypeface.FromFile(LinuxDefaultFile));
            if (chinese is not null) return chinese;
        }

        throw new InvalidDataException($"缺少可用的 PDF 中文字体。请安装文泉驿正黑，或用 {FontFileVariable} 指定中文字体文件的绝对路径。");
    }

    private static SKTypeface? RequireChinese(SKTypeface? typeface)
    {
        if (typeface is null) return null;
        using (var font = new SKFont(typeface, 11))
            if (font.ContainsGlyphs("中文第页金额未知0123456789")) return typeface;
        typeface.Dispose();
        return null;
    }
}
