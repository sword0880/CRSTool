using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Abstractions;

public interface IUpgradePlatform
{
    Task ValidateRegistrationAsync(string program, bool requireAutomatic, CancellationToken cancellationToken);
    Task PauseCleanupAsync(string program, CancellationToken cancellationToken);
    Task DisableAndStopAsync(CancellationToken cancellationToken);
    Task StageAsync(PackageVerificationResult package, string stage, string active, CancellationToken cancellationToken);
    Task EnableStartAndWaitHealthyAsync(string program, TimeSpan timeout, CancellationToken cancellationToken);
}
