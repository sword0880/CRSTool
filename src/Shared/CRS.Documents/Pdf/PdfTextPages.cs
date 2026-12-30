using System.Text;
using UglyToad.PdfPig;

namespace CRS.Documents.Pdf;

/// <summary>长文档逐页提取文字，保留物理页号和表格列间隔。扫描件不猜测内容。</summary>
public static class PdfTextPages
{
    public static IEnumerable<(int Page, string Text)> Read(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 5 or > 40 * 1024 * 1024 || !bytes.AsSpan().StartsWith("%PDF-"u8))
            throw new InvalidDataException("PDF 格式或大小不符。");
        using var doc = PdfDocument.Open(bytes);
        if (doc.NumberOfPages is < 1 or > 700) throw new InvalidDataException("PDF 页数异常。");
        var remaining = 2_000_000;
        for (var n = 1; n <= doc.NumberOfPages; n++)
        {
            token.ThrowIfCancellationRequested();
            var page = doc.GetPage(n);
            if ((remaining -= page.Letters.Count) < 0 || page.Letters.Count > 30000)
                throw new InvalidDataException("PDF 文字超限。");
            var text = new StringBuilder();
            var y = double.PositiveInfinity;
            var line = new List<(double X, double Right, string Text)>();
            void Flush()
            {
                if (line.Count == 0) return;
                double? last = null;
                foreach (var c in line.OrderBy(x => x.X))
                {
                    if (c.X - last > 3.5) text.Append(' ');
                    text.Append(c.Text);
                    last = c.Right;
                }
                text.AppendLine();
                line.Clear();
            }
            foreach (var l in page.Letters.OrderByDescending(l => l.StartBaseLine.Y))
            {
                if (string.IsNullOrWhiteSpace(l.Value)) continue;
                if (y - l.StartBaseLine.Y > 2.2) { Flush(); y = l.StartBaseLine.Y; }
                line.Add((l.StartBaseLine.X, l.BoundingBox.Right, l.Value));
            }
            Flush();
            yield return (n, text.ToString().Normalize(NormalizationForm.FormKC));
        }
    }
}
