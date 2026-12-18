#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ArchivePath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$MihomoLicensePath,
    [switch]$BuildInstaller,
    [switch]$AllowFrameworkDependentWorker,
    [string]$InstallerManagerDirectory,
    [string]$InnoCompilerPath
)
$ErrorActionPreference = 'Stop'
if (-not $BuildInstaller -or [string]::IsNullOrWhiteSpace($InstallerManagerDirectory)) { throw '正式部署工具包必须使用 -BuildInstaller 和自包含 C# 安装管理器；不再生成 PowerShell 部署包。' }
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

    $manager = (Resolve-Path -LiteralPath $InstallerManagerDirectory).Path
    foreach ($entry in @('CRS.Installer.Windows.exe','coreclr.dll')) {
        if (-not (Test-Path -LiteralPath (Get-WorkerChild $manager $entry) -PathType Leaf)) {
            throw "C# 安装管理器缺少自包含载荷文件 $entry。"
        }
    }
    if (-not $AllowFrameworkDependentWorker) {
        foreach ($entry in @('coreclr.dll','Runner/coreclr.dll')) {
            if (-not (Test-Path -LiteralPath (Get-WorkerChild $expanded $entry) -PathType Leaf)) {
                throw "Worker 缺少自包含载荷文件 $entry。"
            }
        }
    }
    $managerFiles = @(Get-WorkerFiles $manager)
    $scriptExtensions = @('.ps1','.psd1','.psm1')
    # 历史升级基线可能自带旧维护脚本；只允许在明确标记的测试夹具中保留。
    $auditedRuntimeFiles = @($managerFiles)
    if (-not $AllowFrameworkDependentWorker) { $auditedRuntimeFiles += @(Get-WorkerFiles $expanded) }
    if (@($auditedRuntimeFiles | Where-Object Extension -in $scriptExtensions).Count) {
        throw 'C# 安装包与正式部署包的运行载荷不可包含 PowerShell 文件。'
    }
    $kitManager = Get-WorkerChild $kit 'installer'
    $null = [IO.Directory]::CreateDirectory($kitManager)
    foreach ($file in $managerFiles) {
        $target = Get-WorkerChild $kitManager ([IO.Path]::GetRelativePath($manager,$file.FullName))
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
    @'
# CRS Worker {0} Windows 部署工具包

从可信渠道核对部署工具包的 SHA-256 后，将整个 ZIP 解压到本机。在提升权限的 Windows 命令行中进入解压目录并运行下列命令。

    installer\\CRS.Installer.Windows.exe deploy-archive worker\\Worker.zip --archive-sha256 {1} --register-manager true

安装管理器会自动判定首装或升级。独立插件升级使用 `plugin-archive`，事务恢复使用 `recover`。运行 `installer\\CRS.Installer.Windows.exe help` 查看参数。
'@ -f $Version, $hash | Set-Content -LiteralPath (Get-WorkerChild $kit 'README.md') -Encoding utf8
    if ($MihomoLicensePath) {
        Copy-Item -LiteralPath $MihomoLicensePath -Destination (Get-WorkerChild $files 'Mihomo-LICENSE.txt')
    }
    $defines = @("/DWorkerVersion=$Version", "/DSetupOutput=$stage")
    $definition = Join-Path $PSScriptRoot 'windows/WorkerSetup.Managed.iss'
    $manifestHash = (Get-FileHash -LiteralPath $manifest).Hash
    $defines += @("/DWorkerManifestHash=$manifestHash", "/DWorkerPayload=$expanded", "/DManagerPayload=$manager")
    & $InnoCompilerPath @defines $definition | Out-Host
    $stagedSetup = Get-WorkerChild $stage 'CRS-Worker-Setup-x64.exe'
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $stagedSetup -PathType Leaf)) {
        throw 'Inno Setup 未生成 Windows Worker 安装程序。'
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
