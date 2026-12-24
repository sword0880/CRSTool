using System.Security.Cryptography;
using System.Text.Json;

namespace CRS.Update.Core;

// Compatibility selector only. The transaction still requires the exact installed manifest digest.
public static class WorkerCoreFingerprint
{
    public static string Compute(string directory)
    {
        using var source = File.OpenRead(Path.Combine(directory, "release.json"));
        if (source.Length is <= 0 or > 2 * 1024 * 1024) throw new InvalidDataException("Invalid Worker manifest size.");
        using var document = JsonDocument.Parse(source, new JsonDocumentOptions { AllowDuplicateProperties = false });
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in Ordered(document.RootElement))
            {
                if (property.Name is "xueqiuPluginUpgradeFromSha256" or "nationalTeamPluginUpgradeFromSha256") continue;
                writer.WritePropertyName(property.Name);
                if (property.Name != "files") { WriteMetadata(writer, property.Value); continue; }
                writer.WriteStartObject();
                foreach (var file in Ordered(property.Value))
                {
                    if (file.Name == "trusted-background-plugins.json" ||
                        file.Name.StartsWith("Plugins/crs.xueqiu-watch/", StringComparison.Ordinal) ||
                        file.Name.StartsWith("Plugins/crs.national-team/", StringComparison.Ordinal)) continue;
                    writer.WriteString(file.Name, file.Value.GetString()!.ToUpperInvariant());
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }

    private static IEnumerable<JsonProperty> Ordered(JsonElement value) =>
        value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal);

    private static void WriteMetadata(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var p in Ordered(value))
            {
                writer.WritePropertyName(p.Name);
                WriteMetadata(writer, p.Value);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray()) WriteMetadata(writer, item);
            writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }

    public static string AssetName(string channel, string version, string worker, string baseline, string? core)
    {
        var selector = core is null ? baseline[..12] : "core-" + core;
        return $"CRS.{channel}.Worker-{version}-worker-{worker}-{selector.ToLowerInvariant()}-win-x64.zip";
    }
}
