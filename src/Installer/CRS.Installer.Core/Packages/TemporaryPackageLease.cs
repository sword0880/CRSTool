namespace CRS.Installer.Core.Packages;

/// <summary>Owns one download path and its private temporary directory.</summary>
public sealed class TemporaryPackageLease : IDisposable, IAsyncDisposable
{
    private int disposed;
    private readonly OwnedStagingDirectory directory;
    public string Path { get; }

    private TemporaryPackageLease(OwnedStagingDirectory directory, string path)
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
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        if (string.IsNullOrWhiteSpace(local)) throw new InvalidOperationException("User application data directory is unavailable.");
        var directory = OwnedStagingDirectory.Create(System.IO.Path.Combine(local, "CRSTool", "InstallerDownloads"));
        return new TemporaryPackageLease(directory, System.IO.Path.Combine(directory.Path, prefix + extension));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        directory.Dispose();
    }

    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}
