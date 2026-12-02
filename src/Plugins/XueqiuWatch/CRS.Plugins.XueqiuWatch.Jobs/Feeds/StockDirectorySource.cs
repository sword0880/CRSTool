using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using CRS.Common.Net;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal static class StockDirectorySource
{
    private static readonly Uri Mainland = new("https://www.cninfo.com.cn/new/data/szse_stock.json");
    private static readonly Uri HongKong = new("https://www.hkex.com.hk/chi/services/trading/securities/securitieslists/ListOfSecurities_c.xlsx");
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const int MaximumDownload = 8 * 1024 * 1024;
    private const int MaximumWorksheet = 64 * 1024 * 1024;

    internal static async Task<Security[]> ReadAsync(CancellationToken token)
    {
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8)
        });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var mainland = ReadBytesAsync(client, Mainland, deadline.Token);
        var hongKong = ReadBytesAsync(client, HongKong, deadline.Token);
        await Task.WhenAll(mainland, hongKong);
        var stocks = ParseMainland(await mainland);
        var comparisons = ParseHongKong(await hongKong, deadline.Token);
        return [.. stocks, .. comparisons];
    }

    private static async Task<byte[]> ReadBytesAsync(HttpClient client, Uri uri, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Referrer = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        return await BoundedContentReader.ReadAsync(response.Content, MaximumDownload, token);
    }

    internal static Security[] ParseMainland(byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        var rows = json.RootElement.GetProperty("stockList");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is < 4000 or > 10000)
            throw new InvalidDataException("巨潮证券目录条数异常。");
        var result = new Dictionary<string, Security>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            if (row.GetProperty("category").GetString() != "A股") continue;
            var code = row.GetProperty("code").GetString() ?? "";
            var market = code.StartsWith('6') ? "沪市" : code.StartsWith('0') || code.StartsWith('3') ? "深市" : "";
            if (market.Length == 0) continue;
            var security = WatchInput.CheckSecurity(new(market, code, row.GetProperty("zwjc").GetString() ?? "", ""));
            if (!result.TryAdd(security.Key, security)) throw new InvalidDataException("巨潮证券代码重复。");
        }
        if (result.Values.Count(x => x.Market == "沪市") < 1500 || result.Values.Count(x => x.Market == "深市") < 1500)
            throw new InvalidDataException("巨潮沪深目录不完整。");
        return result.Values.ToArray();
    }

    internal static Security[] ParseHongKong(byte[] bytes, CancellationToken token)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes, writable: false));
        using var stringsReader = OpenXml(archive, "xl/sharedStrings.xml", 1024 * 1024);
        var strings = XDocument.Load(stringsReader).Root!.Elements(Sheet + "si").Select(x => x.Value).ToArray();
        using var worksheet = OpenXml(archive, "xl/worksheets/sheet1.xml", MaximumWorksheet);
        var result = new Dictionary<string, Security>(StringComparer.Ordinal);
        var hasHeader = false;
        while (worksheet.ReadToFollowing("row", Sheet.NamespaceName))
        {
            token.ThrowIfCancellationRequested();
            using var subtree = worksheet.ReadSubtree();
            var row = XElement.Load(subtree);
            var code = Cell(row, 'A', strings);
            var name = Cell(row, 'B', strings);
            var type = Cell(row, 'C', strings);
            if (code == "股份代號" && name == "股份名稱" && type == "分類") { hasHeader = true; continue; }
            if (!hasHeader || type != "股本") continue;
            var security = WatchInput.CheckSecurity(new("港股", code, name, ""));
            if (!result.TryAdd(security.Key, security)) throw new InvalidDataException("港交所证券代码重复。");
        }
        if (result.Count < 1500) throw new InvalidDataException("港交所股本证券目录不完整。");
        return result.Values.ToArray();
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
