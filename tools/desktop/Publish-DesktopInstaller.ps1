#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$installerProject = Join-Path $repository 'src/Installer/CRS.Desktop.Installer/CRS.Desktop.Installer.csproj'
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Desktop installer publish requires a new output directory.' }
# Same isolated restore approach as the Windows Worker manager. The self-contained,
# single-file graph includes RID/ILLink dependencies absent from the normal solution lock.
# Keep its generated lock in each project's ignored obj directory, never overwrite
# the source-controlled packages.lock.json or disable the ordinary solution lock gate.
& dotnet publish $installerProject -c Release -r win-x64 --self-contained true `
    -p:NuGetLockFilePath=obj/desktop-win-x64.publish.lock.json -p:PublishSingleFile=true `
    -p:IncludeAllContentForSelfExtract=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false `
    -o $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw 'C# 桌面安装管理器发布失败。' }
& (Join-Path $PSScriptRoot 'Remove-DesktopPublishSymbols.ps1') -PublishDirectory $OutputDirectory
& (Join-Path $PSScriptRoot 'Test-DesktopPackage.ps1') -InstallerDirectory $OutputDirectory -SetupScript (Join-Path $PSScriptRoot 'DesktopSetup.iss')
