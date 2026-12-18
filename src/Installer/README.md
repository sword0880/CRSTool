# CRS Installer

The installer is being extracted from the Worker PowerShell deployment scripts.

- `CRS.Installer.Core` contains platform-neutral contracts and transaction concepts.
- `CRS.Installer.Windows` will implement Windows service, ACL, DPAPI and filesystem adapters.
- `CRS.Installer.Cli` will expose administrative commands over the same application services.

See [Windows Installer Refactor](../../docs/architecture/WINDOWS_INSTALLER_REFACTOR.md) for scope, migration mapping, safety invariants and release gates.

These projects are scaffolding only at this stage. They are not yet a replacement for the existing PowerShell installer. Do not use them to install or upgrade a production Worker until the migration and acceptance gates are complete.
