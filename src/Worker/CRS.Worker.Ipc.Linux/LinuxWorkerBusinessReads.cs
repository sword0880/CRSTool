using System.Globalization;
using System.Text.Json;
using CRS.Timing;

namespace CRS.Worker.Ipc;

/// <summary>本机管理员的固定读入口。业务载荷由宿主创建，客户端不能指定任意插件操作。</summary>
internal static class LinuxWorkerBusinessReads
{
    internal const string EtfWatchlist = "GetEtfWatchlist";
    internal const string XueqiuAuthors = "GetXueqiuAuthors";
    internal const string XueqiuLeads = "GetXueqiuLeads";
    private const int MaximumOffset = 1_000_000;

    internal static bool Handles(string command) => command is EtfWatchlist or XueqiuAuthors or XueqiuLeads;

    internal static bool TryMap(BackgroundRequest request, BackgroundRequest basic, out BackgroundRequest dispatch)
    {
        dispatch = request;
        string payload;
        if (request.Command == EtfWatchlist)
        {
            if (request.PageSize is < 1 or > 40 || request != basic with { Cursor = request.Cursor, PageSize = request.PageSize } ||
                !TryEtfCursor(request.Cursor, out var snapshot, out var offset)) return false;
            payload = JsonSerializer.Serialize(new { Operation = "configuration", Snapshot = snapshot, Offset = offset, Count = request.PageSize });
            dispatch = basic with { Command = "QueryPlugin", PluginId = "crs.national-team", Payload = payload };
            return true;
        }

        if (request.Command == XueqiuAuthors)
        {
            if (request != basic) return false;
            payload = """{"operation":"authors"}""";
        }
        else
        {
            if (request != basic with { Cursor = request.Cursor, Payload = request.Payload } ||
                !TryOffset(request.Cursor, out var offset) || !TryPublishedDate(request.Payload, out var publishedOn)) return false;
            payload = JsonSerializer.Serialize(new { operation = "leads", filter = new { publishedOn, offset } });
        }
        dispatch = basic with { Command = WorkerProtocol.PrivatePluginData, PluginId = "crs.xueqiu-watch", Payload = payload };
        return true;
    }

    private static bool TryEtfCursor(string? cursor, out string? snapshot, out int offset)
    {
        snapshot = null;
        offset = 0;
        if (cursor is null) return true;
        var parts = cursor.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var id) || id == Guid.Empty ||
            !TryOffset(parts[1], out offset) || offset == 0) return false;
        snapshot = id.ToString("N");
        return true;
    }

    private static bool TryOffset(string? cursor, out int offset)
    {
        offset = 0;
        return cursor is null || int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset) &&
            offset is >= 0 and <= MaximumOffset;
    }

    private static bool TryPublishedDate(string? value, out DateOnly? date)
    {
        date = null;
        if (value == "all") return true;
        if (value is null)
        {
            date = DateOnly.FromDateTime(BeijingClock.Today);
            return true;
        }
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
            parsed == DateOnly.MinValue) return false;
        date = parsed;
        return true;
    }
}
