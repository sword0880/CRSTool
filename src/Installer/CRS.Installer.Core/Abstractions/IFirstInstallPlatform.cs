using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Abstractions;

/// <summary>OS boundary used by the first-install transaction coordinator.</summary>
public interface IFirstInstallPlatform
{
    Task<IAsyncDisposable> AcquireMaintenanceLockAsync(string dataDirectory, CancellationToken cancellationToken);
    Task<bool> ServiceExistsAsync(CancellationToken cancellationToken);
    Task<bool> ProgramDirectoryExistsAsync(string programDirectory, CancellationToken cancellationToken);
    Task PrepareDirectoriesAsync(string programDirectory, string dataDirectory, CancellationToken cancellationToken);
    Task CopyVerifiedPackageAsync(PackageVerificationResult package, string destinationDirectory, CancellationToken cancellationToken);
    Task ApplyDirectorySecurityAsync(string programDirectory, string dataDirectory, CancellationToken cancellationToken);
    Task RegisterServiceAsync(string executablePath, CancellationToken cancellationToken);
    Task VerifyServiceRegistrationAsync(string executablePath, CancellationToken cancellationToken, bool requireAutomatic = true);
    Task PrepareExistingServiceForRecoveryAsync(string executablePath, CancellationToken cancellationToken);
    Task StartServiceAsync(TimeSpan timeout, CancellationToken cancellationToken);
    Task WaitForHealthAsync(string executablePath, TimeSpan timeout, CancellationToken cancellationToken);
    Task ValidateRetainedDataAsync(string dataDirectory, Guid transactionId, CancellationToken cancellationToken);
    Task StopAndDisableServiceAsync(TimeSpan timeout, CancellationToken cancellationToken);
}
