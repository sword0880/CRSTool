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
    foreach ($name in 'DesktopSetup.iss','Install-DesktopPackage.ps1','Verify-DownloadedDesktopUpdate.ps1') {
        # Windows PowerShell 5.1 needs a BOM to read the shared Chinese shortcut name.
        [IO.File]::WriteAllText((Join-Path $stage $name),
            [IO.File]::ReadAllText((Join-Path $PSScriptRoot $name)), [Text.UTF8Encoding]::new($true))
    }
    & $InnoCompilerPath "/DDesktopVersion=$Version" "/DDesktopArchive=$archive" "/DDesktopArchiveHash=$digest" "/DSetupOutput=$stage" (Join-Path $stage 'DesktopSetup.iss')
    $setup = Join-Path $stage 'CRS-Desktop-Setup-x64.exe'
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $setup -PathType Leaf)) { throw 'Inno Setup 未生成桌面安装程序。' }
    [IO.File]::Copy($setup, $asset)
    $setupDigest = (Get-FileHash -LiteralPath $asset).Hash.ToLowerInvariant()
    [IO.File]::AppendAllText($checksum, "$setupDigest  CRS-Desktop-Setup-x64.exe`n", [Text.Encoding]::ASCII)
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if ($stage.StartsWith($tempRoot + 'crs-desktop-setup-', [StringComparison]::OrdinalIgnoreCase)) {
        [IO.Directory]::Delete($stage, $true)
    }
}
