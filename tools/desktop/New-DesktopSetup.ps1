#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [string]$InnoCompilerPath = (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6/ISCC.exe')
)

$ErrorActionPreference = 'Stop'
$output = (Get-Item -LiteralPath $ReleaseDirectory).FullName
$archive = Join-Path $output "CRS.Desktop.Wpf-$Version-win-x64.zip"
$checksum = Join-Path $output 'SHA256SUMS.txt'
$digest = (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant()
$line = "$digest  $([IO.Path]::GetFileName($archive))"
if ($line -cnotin (Get-Content -LiteralPath $checksum)) { throw '桌面 ZIP 与发行校验清单不一致。' }
$asset = Join-Path $output 'CRS-Desktop-Setup-x64.exe'
if (Test-Path -LiteralPath $asset) { throw '桌面安装程序已存在。' }
$stage = [IO.Directory]::CreateTempSubdirectory('crs-desktop-setup-').FullName
try {
    $repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $installerProject = Join-Path $repository 'src/Installer/CRS.Desktop.Installer/CRS.Desktop.Installer.csproj'
    $installerOutput = Join-Path $stage 'installer-publish'
    # The candidate job runs on a fresh Windows runner: restore the locked project before compilation.
    & dotnet publish $installerProject -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true `
        -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false `
        -o $installerOutput
    if ($LASTEXITCODE -ne 0) { throw 'C# 桌面安装管理器发布失败。' }
    & (Join-Path $PSScriptRoot 'Remove-DesktopPublishSymbols.ps1') -PublishDirectory $installerOutput
    $installer = Join-Path $installerOutput 'CRS.Desktop.Installer.exe'
    if (!(Test-Path -LiteralPath $installer -PathType Leaf)) { throw 'C# 桌面安装管理器未生成。' }
    $iss = Join-Path $PSScriptRoot 'DesktopSetup.iss'
    & (Join-Path $PSScriptRoot 'Test-DesktopPackage.ps1') -InstallerDirectory $installerOutput -SetupScript $iss
    [IO.File]::Copy($iss, (Join-Path $stage 'DesktopSetup.iss'))
    & $InnoCompilerPath "/DDesktopVersion=$Version" "/DDesktopArchive=$archive" "/DDesktopArchiveHash=$digest" `
        "/DSetupOutput=$stage" "/DDesktopInstallerExecutable=$installer" (Join-Path $stage 'DesktopSetup.iss')
    $setup = Join-Path $stage 'CRS-Desktop-Setup-x64.exe'
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $setup -PathType Leaf)) { throw 'Inno Setup 未生成桌面安装程序。' }
    [IO.File]::Copy($setup, $asset)
    & (Join-Path $PSScriptRoot 'Test-DesktopPackage.ps1') -ArchivePath $archive -InstallerDirectory $installerOutput -SetupScript $iss -SetupExecutable $asset -ReportPath (Join-Path $output 'DesktopSetupAudit.json')
    $setupDigest = (Get-FileHash -LiteralPath $asset).Hash.ToLowerInvariant()
    [IO.File]::AppendAllText($checksum, "$setupDigest  CRS-Desktop-Setup-x64.exe" + [Environment]::NewLine, [Text.Encoding]::ASCII)
    $auditPath = Join-Path $output 'DesktopSetupAudit.json'
    $auditDigest = (Get-FileHash -LiteralPath $auditPath).Hash.ToLowerInvariant()
    [IO.File]::AppendAllText($checksum, "$auditDigest  DesktopSetupAudit.json" + [Environment]::NewLine, [Text.Encoding]::ASCII)
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if ($stage.StartsWith($tempRoot + 'crs-desktop-setup-', [StringComparison]::OrdinalIgnoreCase)) {
        [IO.Directory]::Delete($stage, $true)
    }
}
