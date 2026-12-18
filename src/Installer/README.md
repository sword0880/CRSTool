# CRS Installer

The Windows Worker installer is being migrated from PowerShell maintenance scripts to a C# transaction coordinator, packaged by Inno Setup.

## Projects

- `CRS.Installer.Core`: package verification, durable journals, install/upgrade state machines and recovery policy.
- `CRS.Installer.Windows`: Windows SCM, directory ACL, DPAPI and filesystem adapters; Windows administrative command host.
- `CRS.Installer.Cli`: portable, read-only diagnostic and verification commands.

## Current commands

Read-only:
```powershell
CRS.Installer.Windows.exe status
CRS.Installer.Windows.exe verify <package-directory> --manifest-sha256 <trusted-sha256>
CRS.Installer.Cli.exe verify <package-directory> --manifest-sha256 <trusted-sha256>
CRS.Installer.Cli.exe journal <data-directory>
```

Development-only first-install transaction entry (not yet the production Inno Setup path):
```powershell
CRS.Installer.Windows.exe install <package-directory> --manifest-sha256 <trusted-sha256>
```

The first-install coordinator rejects an existing service or program directory, verifies the package before and after copying, applies service-specific ACLs, checks SCM registration, starts the Worker and waits for `--health-probe`. Failed installs retain program/data evidence and write `NeedsManualRepair`; existing databases are never deleted or overwritten.

## Development-only upgrade and recovery commands

```powershell
CRS.Installer.Windows.exe upgrade <package-directory> --manifest-sha256 <trusted-sha256>
CRS.Installer.Windows.exe upgrade <package-directory> --manifest-sha256 <trusted-sha256> --plugin-update crs.national-team
CRS.Installer.Windows.exe recover Status
CRS.Installer.Windows.exe recover RetryCandidate
CRS.Installer.Windows.exe recover RestorePrevious
CRS.Installer.Windows.exe recover ResumeConfirmed
```

The upgrade command is for formal unsigned packages with an independently trusted digest only; development and publisher-certificate modes remain in the legacy scripts. Recovery trusts the recorded release digests in the protected maintenance journal. Both mutating commands need administrator rights; the program and data paths are fixed. Upgrade/recovery share the PowerShell maintenance and owner file locks. No recovery action restores an old database. RestorePrevious requires stop-time data equality when a snapshot exists and is denied after NewFactsPossible. Candidate startup owns Starting and Healthy; the installer commits only after checking the active program and the Worker-written receipt digest. Old program cleanup preserves the current previous generation and only prunes older verified, archived committed generations.

## Visual Studio

The solution contains a virtual `Installer` Solution Folder grouping all three projects. The physical project directories are under `src/Installer/`.

## Safety and release status

These projects are still in migration and acceptance. The first-install command is not yet production-ready: clean Windows VM, ACL, service lifecycle, offline, power-loss and recovery tests remain. The C# upgrade/recovery work currently includes a Worker-compatible format-1 journal, a guarded state machine and a pure recovery decision policy; the Windows host now also contains digest-based upgrade/recovery execution, format-1 snapshots, generation renames, Worker-owned health/receipt confirmation and repair handling. This is a development path pending CI/Windows VM acceptance.

Do not replace the existing PowerShell/Inno Setup production path until all release gates in [Windows Installer Refactor](../../docs/architecture/WINDOWS_INSTALLER_REFACTOR.md) have passed. PowerShell remains the production fallback during this migration.
