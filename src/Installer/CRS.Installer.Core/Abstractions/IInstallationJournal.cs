using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Abstractions;

/// <summary>
/// Durable, atomic journal persistence. Implementations must flush each state transition.
/// </summary>
public interface IInstallationJournal
{
    Task<InstallationJournalEntry?> ReadAsync(CancellationToken cancellationToken);
    Task WriteAsync(InstallationJournalEntry entry, CancellationToken cancellationToken);
}
