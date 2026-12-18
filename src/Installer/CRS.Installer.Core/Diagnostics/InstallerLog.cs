using System.Text.Json;

namespace CRS.Installer.Core.Diagnostics;

/// <summary>Minimal structured JSON-lines logger; never pass secrets or credential material.</summary>
public sealed class InstallerLog
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public InstallerLog(string path) => _path = Path.GetFullPath(path);

    public async Task WriteAsync(string level, string eventName, Guid? transactionId = null,
        IReadOnlyDictionary<string, object?>? properties = null, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var entry = new
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Level = level,
            Event = eventName,
            TransactionId = transactionId,
            Properties = properties ?? new Dictionary<string, object?>()
        };
        var line = JsonSerializer.Serialize(entry) + Environment.NewLine;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await File.AppendAllTextAsync(_path, line, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
