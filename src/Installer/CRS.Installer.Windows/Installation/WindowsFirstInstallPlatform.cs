using System.Diagnostics;
using CRS.Installer.Core.Abstractions;
using CRS.Installer.Core.Packages;
using CRS.Installer.Windows.Security;
using CRS.Installer.Windows.Services;

namespace CRS.Installer.Windows.Installation;

/// <summary>Windows implementation of the first-install transaction boundary.</summary>
public sealed class WindowsFirstInstallPlatform : IFirstInstallPlatform
{
    private readonly WindowsServiceManager _services = new();

    public async Task<IAsyncDisposable> AcquireMaintenanceLockAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        EnsureWindows();
        var data = Path.GetFullPath(dataDirectory);
        EnsureNoReparsePoints(data);
        Directory.CreateDirectory(data);
        var path = CRS.Installer.Core.Transactions.UpgradeFiles.Child(data, "maintenance.lock");
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                    4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
                return new AsyncFileLock(stream);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, cancellationToken);
            }
        }
    }

    public Task<bool> ServiceExistsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_services.Exists());
    }

    public Task<bool> ProgramDirectoryExistsAsync(string programDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Directory.Exists(Path.GetFullPath(programDirectory)) ||
                               File.Exists(Path.GetFullPath(programDirectory)));
    }

    public Task PrepareDirectoriesAsync(string programDirectory, string dataDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var program = Path.GetFullPath(programDirectory);
        var data = Path.GetFullPath(dataDirectory);
        EnsureNoReparsePoints(program);
        EnsureNoReparsePoints(data);
        if (Directory.Exists(program) || File.Exists(program))
            throw new IOException("Worker program directory already exists.");
        Directory.CreateDirectory(program);
        Directory.CreateDirectory(data);
        EnsureNoReparsePoints(program);
        EnsureNoReparsePoints(data);
        return Task.CompletedTask;
    }

    public async Task CopyVerifiedPackageAsync(PackageVerificationResult package, string destinationDirectory,
        CancellationToken cancellationToken)
    {
        if (!package.IsValid || package.Manifest is null)
            throw new InvalidDataException("Only a verified Worker package can be copied.");
        var root = Path.GetFullPath(package.PackageDirectory);
        var destination = Path.GetFullPath(destinationDirectory);
        foreach (var relative in package.VerifiedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = SafeCombine(root, relative);
            var target = SafeCombine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await input.CopyToAsync(output, cancellationToken);
            await output.FlushAsync(cancellationToken);
            output.Flush(flushToDisk: true);
        }

        await CopyMetadataAsync(Path.Combine(root, "release.json"), Path.Combine(destination, "release.json"), cancellationToken);
        var signature = Path.Combine(root, "release.json.p7s");
        if (File.Exists(signature))
            await CopyMetadataAsync(signature, Path.Combine(destination, "release.json.p7s"), cancellationToken);
    }

    public Task ApplyDirectorySecurityAsync(string programDirectory, string dataDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WindowsDirectoryAcl.ApplyProgramDirectory(programDirectory);
        WindowsDirectoryAcl.ApplyDataDirectory(dataDirectory);
        return Task.CompletedTask;
    }

    public Task RegisterServiceAsync(string executablePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _services.Install(executablePath);
        return Task.CompletedTask;
    }

    public Task VerifyServiceRegistrationAsync(string executablePath, CancellationToken cancellationToken, bool requireAutomatic = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _services.VerifyRegistration(executablePath, requireAutomatic: requireAutomatic);
        return Task.CompletedTask;
    }

    public Task PrepareExistingServiceForRecoveryAsync(string executablePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _services.VerifyRegistration(executablePath, requireAutomatic: false);
        _services.Disable();
        _services.StopAndWait(TimeSpan.FromSeconds(30));
        _services.RepairRegistration(executablePath);
        return Task.CompletedTask;
    }

    public Task StartServiceAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _services.Enable();
        _services.StartAndWait(timeout);
        return Task.CompletedTask;
    }

    public async Task WaitForHealthAsync(string executablePath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    ArgumentList = { "--health-probe" },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            try
            {
                if (!process.Start())
                    throw new InvalidOperationException("Worker health probe process could not be started.");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                await process.WaitForExitAsync(probeTimeout.Token);
                if (process.ExitCode == 0)
                    return;
                lastError = new InvalidOperationException("Worker health probe returned a non-zero exit code.");
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                cancellationToken.ThrowIfCancellationRequested();
                lastError = new TimeoutException("Worker health probe exceeded its per-attempt timeout.");
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                lastError = error;
            }

            await Task.Delay(500, cancellationToken);
        }

        throw new TimeoutException("Worker application health did not become ready before the installation deadline.", lastError);
    }

    public Task StopAndDisableServiceAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_services.Exists())
        {
            _services.StopAndWait(timeout);
            _services.Disable();
        }
        return Task.CompletedTask;
    }

    private static async Task CopyMetadataAsync(string source, string destination, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await input.CopyToAsync(output, cancellationToken);
        await output.FlushAsync(cancellationToken);
        output.Flush(flushToDisk: true);
    }

    private static string SafeCombine(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new InvalidDataException("Package contains an unsafe relative path.");
        var normalized = relative.Replace('\\', '/');
        if (normalized.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new InvalidDataException("Package contains an unsafe path segment.");
        var full = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Package path escapes its root.");
        return full;
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Installer paths cannot contain symbolic links or reparse points.");
            }
            current = Path.GetDirectoryName(current);
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows first-install operations require Windows.");
    }

    private sealed class AsyncFileLock(FileStream stream) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await stream.DisposeAsync();
    }
}
