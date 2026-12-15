#Requires -Version 7.4
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('crs.xueqiu-watch','crs.national-team')][string]$PluginId,
    [Parameter(Mandatory)][string]$ArchivePath,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ArchiveSha256,
    [switch]$VerifyOnly,
    [ValidateRange(300,1800)][int]$StartupTimeoutSeconds=420
)

Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw '请使用 Windows x64 PowerShell 7。'
}
Import-Module (Join-Path $PSScriptRoot 'WorkerMaintenance.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'WorkerUpgradeTransaction.psm1') -Force
. (Join-Path $PSScriptRoot 'WorkerReleaseArchive.ps1')

$programFiles=[Environment]::GetFolderPath('ProgramFiles')
$program=Get-WorkerChild $programFiles 'CRS/Background'
$name='CRSBackgroundService'
Assert-WorkerServiceRegistration $name $program -RequireAutomatic
$stage=New-WorkerPrivateStage $programFiles
try {
    $archive=(Get-Item -LiteralPath $ArchivePath).FullName
    Assert-WorkerNoLinks $archive
    $delta=Get-WorkerChild $stage 'delta'
    $candidate=Get-WorkerChild $stage 'candidate'
    Expand-VerifiedArchive $archive $delta $ArchiveSha256
    $result=Merge-WorkerPluginDelta $program $delta $candidate $PluginId
    $result | Add-Member -NotePropertyName Action -NotePropertyValue Verified
    if ($VerifyOnly) { $result; return }

    & (Join-Path $PSScriptRoot 'Upgrade-Service.ps1') -PackageDirectory $candidate -ExpectedManifestSha256 $result.ManifestSha256 -PluginUpdate $PluginId -StartupTimeoutSeconds $StartupTimeoutSeconds | Out-Host
    $null=Test-WorkerPackage $program -ExpectedManifestSha256 $result.ManifestSha256
    $installed=Get-WorkerPluginIndex $program $PluginId
    if ($installed.Entry.version -cne $result.PluginVersion -or (Get-Service -Name $name).Status -ne 'Running') {
        throw 'Worker 服务状态或已安装的插件版本不一致。'
    }
    $operations=New-WorkerServiceOperations $name $program
    if (-not (& $operations.Health)) { throw 'Worker 应用健康检查未通过。' }
    $result.Action='Upgraded'
    $result | Add-Member -NotePropertyName HealthProbe -NotePropertyValue Passed
    $result
} finally {
    try {
        $null=@(Get-WorkerFiles $stage)
        [IO.Directory]::Delete($stage,$true)
    } catch { Write-Warning "无法删除本次 Worker 私有暂存目录：$stage" }
}
