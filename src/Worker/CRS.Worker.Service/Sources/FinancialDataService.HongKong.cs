using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using CRS.Common.Net;
using CRS.Worker.Abstractions;

namespace CRS.Worker.Service;

public sealed partial class FinancialDataService
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const int MaximumWorksheet = 64 * 1024 * 1024;
    private static readonly HttpClient Exchange = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(8)
    });

    private async Task<FinancialDataReply> HongKongDirectoryAsync(CancellationToken token)
    {
        try
        {
            using var lease = await sources.AcquireAsync(ResearchPluginId, "www.hkex.com.hk",
                new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0), token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://www.hkex.com.hk/chi/services/trading/securities/securitieslists/ListOfSecurities_c.xlsx");
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
            request.Headers.Referrer = new Uri("https://www.hkex.com.hk/");
            using var response = await (exchangeClient ?? Exchange).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                lease.Complete((int)response.StatusCode, response.Headers.RetryAfter?.Date);
                return new(response.StatusCode == HttpStatusCode.TooManyRequests ? "RateLimited" : "Unavailable");
            }
            var bytes = await BoundedContentReader.ReadAsync(response.Content, 8 * 1024 * 1024, deadline.Token);
            var data = ParseHongKongDirectory(bytes, deadline.Token);
            lease.Complete(200, null);
            return new("Ok", data);
        }
        catch (SourceBudgetUnavailableException) { return new("RateLimited"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("Unavailable"); }
        catch (Exception e) when (e is HttpRequestException or IOException or XmlException or InvalidDataException)
        { return new("DirectoryUnavailable"); }
    }

    internal static byte[] ParseHongKongDirectory(byte[] bytes, CancellationToken token)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes, writable: false));
        using var stringsReader = OpenXml(archive, "xl/sharedStrings.xml", 1024 * 1024);
        var strings = XDocument.Load(stringsReader).Root!.Elements(Sheet + "si").Select(x => x.Value).ToArray();
        using var worksheet = OpenXml(archive, "xl/worksheets/sheet1.xml", MaximumWorksheet);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var hasHeader = false;
        while (worksheet.ReadToFollowing("row", Sheet.NamespaceName))
        {
            token.ThrowIfCancellationRequested();
            using var subtree = worksheet.ReadSubtree();
            var row = XElement.Load(subtree);
            var code = Cell(row, 'A', strings);
            var name = Cell(row, 'B', strings);
            var type = Cell(row, 'C', strings);
            if (code == "股份代號" && name == "股份名稱" && type == "分類" && Cell(row, 'Q', strings) == "交易貨幣")
            {
                hasHeader = true;
                continue;
            }
            // 只收主板和创业板的港元普通股，排除重复人民币柜台、权证、基金、债券等。
            if (!hasHeader || type != "股本" || Cell(row, 'Q', strings) != "HKD" ||
                Cell(row, 'D', strings) is not ("股本證券(主板)" or "股本證券(創業板)")) continue;
            if (code.Length != 5 || !code.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(name) ||
                name.Length > 80 || name.Any(char.IsControl)) throw new InvalidDataException("港股目录字段无效。");
            if (!result.TryAdd("HK." + code, name)) throw new InvalidDataException("港交所证券代码重复。");
        }
        if (result.Count is < 1500 or > 6000) throw new InvalidDataException("港交所股本证券目录不完整。");
        using var output = new MemoryStream();
        using (var zip = new GZipStream(output, CompressionLevel.Fastest, true)) JsonSerializer.Serialize(zip, result);
        if (output.Length > 80 * 1024) throw new InvalidDataException("港股目录超过数据网关上限。");
        return output.ToArray();
    }

    private static string Cell(XElement row, char column, string[] strings)
    {
        var cell = row.Elements(Sheet + "c").FirstOrDefault(x => (string?)x.Attribute("r") is { Length: >= 2 } address &&
            address[0] == column && char.IsAsciiDigit(address[1]));
        if ((string?)cell?.Attribute("t") == "inlineStr") return cell.Element(Sheet + "is")?.Value ?? "";
        var value = cell?.Element(Sheet + "v")?.Value ?? "";
        if ((string?)cell?.Attribute("t") != "s") return value;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && (uint)index < strings.Length)
            return strings[index];
        throw new InvalidDataException("港交所证券目录包含无效文本索引。");
    }

    private static XmlReader OpenXml(ZipArchive archive, string path, int maximum)
    {
        var entry = archive.GetEntry(path);
        if (entry is null || entry.Length is < 1 || entry.Length > maximum)
            throw new InvalidDataException("港交所证券目录工作表缺失或过大。");
        return XmlReader.Create(entry.Open(), new XmlReaderSettings
        {
            CloseInput = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = maximum
        });
    }
}
