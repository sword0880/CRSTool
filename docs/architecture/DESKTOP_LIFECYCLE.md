# WPF Desktop Lifecycle

## Ownership

`DesktopLifecycle` is the single process-level state owner. WPF windows are views of a lifecycle state; closing a window is not, by itself, a process-exit instruction.

The current state machine is implemented in:

- `src/Desktop/CRS.Desktop.Wpf/Services/DesktopLifecycle.cs`
- `src/Desktop/CRS.Desktop.Wpf/App.xaml.cs`

## States and legal transitions

| State | Meaning | Allowed next state |
|---|---|---|
| `Starting` | Process initialized; first authentication has not started | `Authenticating`, `Exiting` |
| `Locked` | No authenticated workspace is alive | `Authenticating`, `Exiting` |
| `Authenticating` | Vault authentication UI/provider is active | `Active`, `Locked`, `Exiting` |
| `Active` | Authenticated workspace and its session resources are alive | `Locking`, `Exiting`, `Updating` |
| `Locking` | Workspace is being hidden, cancelled, cleared, closed and vault-locked | `Locked`, `Exiting` |
| `Exiting` | Process shutdown and one-time resource disposal | terminal |
| `Updating` | Process is leaving to launch a verified staged desktop version | terminal for this process |

All transitions are atomic. Windows session, power and RDP events may be duplicated; only the first `Active -> Locking` transition is admitted.

## Lifecycle boundaries

### Lock

1. Admit only `Active -> Locking`.
2. Stop idle monitoring and input activity observation.
3. Hide the workspace and abort any modal database-management window.
4. Cancel page/plugin/background work and clear sensitive view-model state.
5. Lock the vault and close the old workspace.
6. Complete `Locking -> Locked`.

Lock does not call `Application.Shutdown` and does not dispose process-wide composition services.

### Unlock / authentication

1. Admit only `Starting|Locked -> Authenticating`.
2. Run the current vault authentication UI.
3. On success, transition to `Active` and create a new workspace/session graph.
4. On cancellation, return to `Locked`; the caller then makes an explicit process-exit decision.

The lifecycle state does not encode a specific authentication method. Password, MFA, Windows Hello, security-key or future providers can be selected behind the authentication UI/service boundary without changing lock or process-exit semantics.

### Process exit

1. Request `Exiting` explicitly, or enter it from `OnExit` when WPF/Windows shuts the process down.
2. Stop timers and detach Windows event handlers.
3. Best-effort prepare/clear the active workspace.
4. Lock and dispose the vault.
5. Shut down process-wide composition resources exactly once.

A workspace `Closed` event requests process exit only when the lifecycle is `Active`. Closing the old workspace while `Locking` is expected and must not end the process.

### Desktop update

A verified update restart is a distinct `Active -> Updating` transition. The staged executable is launched only from `OnExit` while the state is `Updating`. Normal exit must never accidentally launch a staged update, and a lock event must never become an update restart.

## Desktop PowerShell removal boundary

The installed WPF client must not launch PowerShell for update verification, installation, recovery, shortcut management or version cleanup.

- Desktop update manifest CMS verification, Authenticode verification and Start Menu shortcut replacement are implemented in `DesktopUpdateVerifier.cs`.
- First installation is coordinated by the minimal `CRS.Desktop.Installer.exe`, implemented in C# with archive SHA-256 verification, bounded ZIP extraction, path/reparse-point rejection, payload version verification and same-volume directory commit.
- Desktop first install and independent plugin activation share `JsonInstallationJournal`, `InstallationStage` and `InstallerLog` with Worker installation. Plugin database-schema migration retains its domain-specific generation journal, while its lifecycle events also flow through `InstallerLog`.
- The Inno Setup package embeds the C# installer executable. Inno Setup is the user-facing bootstrapper; it does not invoke `powershell.exe` or extract/execute `.ps1` files.
- PowerShell scripts may remain in repository build/CI tooling (for example, publishing and development-plugin synchronization), but they must not be embedded in the Desktop package or invoked by the installed WPF application.

Any future Desktop maintenance feature must be added to the C# installer/update services and covered by Windows regression tests before release.

## Installed desktop version retention

Desktop releases are installed into version-specific directories under either:

- `%ProgramFiles%\\CRS\\Desktop\\x.y.z` for the machine-wide Inno Setup installation.
- `%LOCALAPPDATA%\\CRSTool\\DesktopVersions\\x.y.z` for the per-user update path.

At application startup, `DesktopVersionRetention` scans only direct child directories whose names are canonical three-part versions. It retains the two highest versions (the current/latest installation and one rollback version) and removes older version directories. Non-version directories such as setup backups, update staging folders and the download cache are outside this retention rule and are not touched.

The directory containing the running process is always retained. If an older copy is still running or Windows locks any of its files, deletion is best-effort and is retried on a later launch. Cleanup errors must never block application startup. Regression coverage is included in `--desktop-release-checks`.

The Worker background data-cleanup task also inventories the machine-wide `%ProgramFiles%\\CRS\\Desktop` directory as a separate `DesktopVersion` category. It uses the same two-version retention target, but deletes only after an explicitly submitted cleanup task. The Worker re-evaluates the newest two versions immediately before deletion, so a version installed after preview cannot be removed. This Worker cleanup path does not scan the per-user `%LOCALAPPDATA%\\CRSTool\\DesktopVersions` directory.

## Windows session and remote desktop events

Session lock, logoff, console disconnect, remote disconnect, suspend and resume are lock signals, not process-exit signals. Repeated signals are idempotent. If a database restore dialog has already entered the lock transition, a subsequent session event closes that dialog and lets the existing transition complete; it must not start a second workspace teardown.

## Extension rules

- Windows Hello belongs to authentication/provider selection, not to `DesktopLifecycle`.
- RDP reconnect/disconnect belongs to session-event adaptation; it may request lock but may not directly close the process.
- Auto-update may enter `Updating` only after package verification and explicit restart approval.
- New windows must declare whether they are workspace-owned, authentication-owned or process-owned. Do not infer the application lifetime from `Application.Current.Windows.Count`.
- New shutdown paths must call the explicit exit request; they must not reuse the lock path.
- Add transition tests whenever a state or transition is added. Keep inactivity timeout tests separate from lifecycle tests.

## Regression coverage

Run on Windows:

```powershell
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --automatic-lock-checks
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --desktop-lifecycle-checks
```
