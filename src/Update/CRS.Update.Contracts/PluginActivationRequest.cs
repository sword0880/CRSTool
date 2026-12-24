using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CRS.Update.Contracts;

// Shared wire contract. No executable, path, service, command or URL supplied by the caller.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PluginActivationRequest(int Protocol, Guid RequestId, string Plugin, string Version,
    string Baseline, string Digest, long Bytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoreHash = null)
{
    internal const string Service = "CRSUpdateAgent";
    internal const string Pipe = "CRS.Update.Agent.v1";
    internal const int MaxBytes = 256 * 1024 * 1024;
    internal const byte Ready = 1, Commit = 2, Rejected = 3, Retry = 4, Probe = 5, Alive = 6, Prepare = 7, Upload = 8;

    internal (string Tag, string Name) Asset(string workerVersion)
    {
        static bool ValidVersion(string text) => System.Version.TryParse(text, out var v) &&
            v.Build >= 0 && v.Revision < 0 && v.ToString(3) == text;
        static bool Hash(string text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);
        if ((Protocol == 1 ? CoreHash is not null : Protocol != 2 || CoreHash is null || !Hash(CoreHash)) ||
            RequestId == Guid.Empty || !ValidVersion(Version) || !ValidVersion(workerVersion) ||
            !Hash(Baseline) || !Hash(Digest) || Bytes is <= 0 or > MaxBytes)
            throw new InvalidDataException("Invalid plugin activation identity.");
        var (tag, name) = Plugin switch
        {
            "crs.national-team" => ("plugin-national-team-v", "NationalTeam"),
            "crs.xueqiu-watch" => ("plugin-xueqiu-watch-v", "XueqiuWatch"),
            _ => throw new InvalidDataException("Unknown plugin channel.")
        };
        return (tag + Version, Core.WorkerCoreFingerprint.AssetName(name, Version, workerVersion, Baseline, CoreHash));
    }

    internal void VerifyPublication(byte[] json, string workerVersion)
    {
        var asset = Asset(workerVersion);
        using var doc = JsonDocument.Parse(json);
        var release = doc.RootElement;
        if (release.GetProperty("tag_name").GetString() != asset.Tag ||
            release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException("Not a stable release.");
        var matches = release.GetProperty("assets").EnumerateArray()
            .Where(x => x.GetProperty("name").GetString() == asset.Name).Take(2).ToArray();
        if (matches is not [var file] || file.GetProperty("state").GetString() != "uploaded" ||
            file.GetProperty("size").GetInt64() != Bytes ||
            !string.Equals(file.GetProperty("digest").GetString(), "sha256:" + Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Asset is not bound to the published release.");
    }

    internal async Task CopyArchiveAsync(Stream source, Stream target, CancellationToken token)
    {
        if (Bytes is <= 0 or > MaxBytes) throw new InvalidDataException();
        var buffer = new byte[65536];
        long left = Bytes;
        while (left > 0)
        {
            var block = buffer.AsMemory(0, (int)Math.Min(left, buffer.Length));
            await source.ReadExactlyAsync(block, token);
            await target.WriteAsync(block, token);
            left -= block.Length;
        }
    }

    internal async Task SendAsync(Stream stream, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(this);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(payload, token);
    }

    internal static async Task<PluginActivationRequest> ReceiveAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is <= 0 or > 2048) throw new InvalidDataException("Invalid activation frame.");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, token);
        return JsonSerializer.Deserialize<PluginActivationRequest>(payload) ?? throw new InvalidDataException();
    }

    internal static async Task<byte> ReadSignalAsync(Stream stream, CancellationToken token)
    {
        var signal = new byte[1];
        await stream.ReadExactlyAsync(signal, token);
        return signal[0];
    }
}
