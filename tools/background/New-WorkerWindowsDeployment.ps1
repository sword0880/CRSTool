#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ArchivePath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$MihomoLicensePath,
    [switch]$BuildInstaller,
    [string]$InstallerManagerDirectory,
    [string]$InnoCompilerPath
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'WorkerMaintenance.psm1') -Force
. (Join-Path $PSScriptRoot 'WorkerReleaseArchive.ps1')

$output = [IO.Path]::GetFullPath($OutputDirectory)
Assert-WorkerNoLinks $output
$null = [IO.Directory]::CreateDirectory($output)
$result = Get-WorkerChild $output 'CRS-Worker-Windows-Deploy.zip'
if (Test-Path -LiteralPath $result) { throw '部署工具包已存在。' }
$setup = Get-WorkerChild $output 'CRS-Worker-Setup-x64.exe'
if ($InstallerManagerDirectory -and -not $BuildInstaller) { throw 'C# 安装管理器载荷需要 -BuildInstaller。' }
if ($BuildInstaller) {
    if (Test-Path -LiteralPath $setup) { throw 'Windows Worker 安装程序已存在。' }
    if (-not $InnoCompilerPath) {
        $command = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($command) { $InnoCompilerPath = $command.Source }
        else {
            $InnoCompilerPath = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6/ISCC.exe'
        }
    }
    if (-not (Test-Path -LiteralPath $InnoCompilerPath -PathType Leaf)) {
        throw '需要 Inno Setup 6.7 或更新版本。可用 -InnoCompilerPath 指定 ISCC.exe。'
    }
    $InnoCompilerPath = (Resolve-Path -LiteralPath $InnoCompilerPath).Path
}
$stage = Get-WorkerChild $output ('deploy-kit-' + [guid]::NewGuid().ToString('N'))
$tempZip = $stage + '.zip'
try {
    $kit = Get-WorkerChild $stage 'kit'
    $files = Get-WorkerChild $kit 'worker'
    $null = [IO.Directory]::CreateDirectory($files)
    $archive = Get-WorkerChild $files 'Worker.zip'
    Copy-Item -LiteralPath $ArchivePath -Destination $archive
    $hash = (Get-FileHash -LiteralPath $archive).Hash
    $expanded = Get-WorkerChild $stage 'check'
    Expand-VerifiedArchive $archive $expanded $hash
    $manifest = Get-WorkerChild $expanded 'release.json'
    $release = Test-WorkerPackage $expanded -ExpectedManifestSha256 (Get-FileHash -LiteralPath $manifest).Hash
    if ($release.version -cne $Version -or -not $release.ContainsKey('development') -or
        $release.development -isnot [bool] -or $release.development) {
        throw '部署工具包需要与指定版本一致的正式 Windows Worker 发行。'
    }

    $scripts = @('Deploy-WorkerWindows.ps1','WorkerReleaseArchive.ps1','Install-Service.ps1','Upgrade-Service.ps1',
        'WorkerMaintenance.psm1','WorkerUpgradeTransaction.psm1','Recover-Service.ps1','Update-WorkerPlugin.ps1','Update-XueqiuWorkerPlugin.ps1')
    foreach ($script in $scripts) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination $files
    }
    if ($MihomoLicensePath) {
        Copy-Item -LiteralPath $MihomoLicensePath -Destination (Get-WorkerChild $files 'Mihomo-LICENSE.txt')
    }
    @"
@echo off
setlocal
set "CRS_WORKER_KIT=%~dp0"
set "CRS_PWSH=%ProgramFiles%\PowerShell\7\pwsh.exe"
if not exist "%CRS_PWSH%" (
    echo Install PowerShell 7.4 or newer, then run this file again.
    pause
    exit /b 1
)
"%CRS_PWSH%" -NoLogo -NoProfile -NonInteractive -Command "& { try { Start-Process -FilePath `$env:CRS_PWSH -Verb RunAs -WorkingDirectory `$env:CRS_WORKER_KIT -ArgumentList '-NoLogo -NoProfile -NoExit -File .\worker\Deploy-WorkerWindows.ps1 -Version $Version -ArchivePath .\worker\Worker.zip -ArchiveSha256 $hash' -ErrorAction Stop } catch { [Console]::Error.WriteLine(`$_.Exception.Message); exit 1 } }"
if errorlevel 1 pause
"@ -replace '\r?\n', "`r`n" | Set-Content -LiteralPath (Get-WorkerChild $kit 'Deploy-Worker.cmd') -Encoding ascii
    @'
# CRS Worker {0} Windows 部署

1. 用 Windows x64，安装系统级 PowerShell 7.4 或更新版本和 .NET 10 x64 运行时。
2. 从管理员指定的渠道取得此 ZIP，完整解压到一个目录，双击 **Deploy-Worker.cmd**，然后确认 Windows 管理员授权提示。
3. 部署完成时窗口显示 `Action`、`Version` 和 `HealthProbe`。看到 `HealthProbe` 为 `Passed` 后可关闭窗口。出现错误时，把窗口中的报错发给管理员。

脚本自动判断首次安装或升级已有服务。`worker` 子目录内含发行包和维护脚本，部署时保留整个目录。
'@ -f $Version | Set-Content -LiteralPath (Get-WorkerChild $kit 'README.md') -Encoding utf8
    if ($BuildInstaller) {
        $defines = @("/DWorkerVersion=$Version", "/DSetupOutput=$stage")
        if ($InstallerManagerDirectory) {
            $manager = (Resolve-Path -LiteralPath $InstallerManagerDirectory).Path
            foreach ($relative in @('CRS.Installer.Windows.exe','coreclr.dll')) {
                if (-not (Test-Path -LiteralPath (Get-WorkerChild $manager $relative) -PathType Leaf)) {
                    throw "C# 安装管理器缺少自包含载荷文件 $relative。"
                }
            }
            foreach ($relative in @('coreclr.dll','Runner/coreclr.dll')) {
                if (-not (Test-Path -LiteralPath (Get-WorkerChild $expanded $relative) -PathType Leaf)) {
                    throw "Worker 缺少自包含载荷文件 $relative。"
                }
            }
            $definition = Join-Path $PSScriptRoot 'windows/WorkerSetup.Managed.iss'
            $manifestHash = (Get-FileHash -LiteralPath $manifest).Hash
            $defines += @("/DWorkerManifestHash=$manifestHash", "/DWorkerPayload=$expanded", "/DManagerPayload=$manager")
        } else {
            $definition = Join-Path $PSScriptRoot 'windows/WorkerSetup.iss'
            $defines += @("/DWorkerArchiveHash=$hash", "/DWorkerPayload=$files")
        }
        & $InnoCompilerPath @defines $definition | Out-Host
        $stagedSetup = Get-WorkerChild $stage 'CRS-Worker-Setup-x64.exe'
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $stagedSetup -PathType Leaf)) {
            throw 'Inno Setup 未生成 Windows Worker 安装程序。'
        }
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($kit, $tempZip, 'NoCompression', $false)
    [IO.File]::Move($tempZip, $result)
    if ($BuildInstaller) { [IO.File]::Move($stagedSetup, $setup) }
    $result
} finally {
    [IO.File]::Delete($tempZip)
    if ([IO.Directory]::Exists($stage)) {
        $null = @(Get-WorkerFiles $stage)
        [IO.Directory]::Delete($stage, $true)
    }
}
