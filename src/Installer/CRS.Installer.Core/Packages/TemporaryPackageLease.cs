namespace CRS.Installer.Core.Packages;

/// <summary>Owns one download path and its private temporary directory.</summary>
public sealed class TemporaryPackageLease : IDisposable, IAsyncDisposable
{
    private int disposed;
    private readonly string directory;
    public string Path { get; }

    private TemporaryPackageLease(string directory, string path)
    {
        this.directory = directory;
        Path = path;
    }

    public static TemporaryPackageLease Create(string prefix, string extension)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
            prefix is "." or "..")
            throw new ArgumentException("Temporary package prefix is invalid.", nameof(prefix));
        if (string.IsNullOrWhiteSpace(extension) || extension.Length < 2 || extension[0] != '.' ||
            extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new ArgumentException("Temporary package extension is invalid.", nameof(extension));
        var directory = System.IO.Directory.CreateTempSubdirectory("CRS-Package-").FullName;
        return new TemporaryPackageLease(directory, System.IO.Path.Combine(directory, prefix + extension));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            CRS.Installer.Core.Transactions.UpgradeFiles.RejectLinks(Path);
            File.Delete(Path);
            Directory.Delete(directory, recursive: false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or
            UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Never follow links or mask the original download/install result.
            System.Diagnostics.Trace.TraceWarning("Temporary package cleanup failed: {0}", error.GetType().Name);
        }
    }

    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}
