namespace CRS.Installer.Core.Abstractions;

/// <summary>Operating-system service lifecycle boundary.</summary>
public interface IWorkerServiceController
{
    Task<bool> IsInstalledAsync(CancellationToken cancellationToken);
    Task<bool> IsRunningAsync(CancellationToken cancellationToken);
    Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken);
    Task StartAsync(TimeSpan timeout, CancellationToken cancellationToken);
    Task InstallAsync(string executablePath, string serviceIdentity, CancellationToken cancellationToken);
    Task VerifyRegistrationAsync(string expectedExecutablePath, string expectedIdentity, CancellationToken cancellationToken);
}
