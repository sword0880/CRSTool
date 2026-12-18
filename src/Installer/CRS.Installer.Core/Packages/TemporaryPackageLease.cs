namespace CRS.Installer.Core.Packages;

/// <summary>
/// Owns a downloaded package file. Disposal closes any consumer-owned handle first,
/// then removes only the uniquely-created temporary file.
/// </summary>
public sealed class TemporaryPackageLease : IDisposable, IAsyncDisposable
{
    private int disposed;
    public string Path { get; }

    private TemporaryPackageLease(string path) => Path = System.IO.Path.GetFullPath(path);

    public static TemporaryPackageLease Create(string prefix, string extension)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Temporary package prefix is invalid.", nameof(prefix));
        if (string.IsNullOrWhiteSpace(extension) || extension[0] != '.' ||
            extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new ArgumentException("Temporary package extension is invalid.", nameof(extension));
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            $"{prefix}-{Guid.NewGuid():N}{extension}");
        return new TemporaryPackageLease(path);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            CRS.Installer.Core.Transactions.UpgradeFiles.RejectLinks(Path);
            if (File.Exists(Path)) File.Delete(Path);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (IOException error) when (error is not InvalidDataException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
    }

    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}
