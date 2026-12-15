#Requires -Version 7.0
#Requires -RunAsAdministrator
param([Parameter(Mandatory)][string]$PackageDirectory,[string]$TrustedPublisherThumbprint,[switch]$AllowDevelopmentPackage,
    [ValidateRange(300,1800)][int]$StartupTimeoutSeconds=300,[switch]$AllowInstalledDevelopmentPackage,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedManifestSha256,
    [ValidateSet('crs.xueqiu-watch','crs.national-team')][string]$PluginUpdate)
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'WorkerMaintenance.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'WorkerUpgradeTransaction.psm1') -Force
$name='CRSBackgroundService'
$program=[IO.Path]::GetFullPath((Join-Path $env:ProgramFiles 'CRS/Background'))
$data=[IO.Path]::GetFullPath((Join-Path $env:ProgramData 'CRS/Background'))
# 正式入口保持固定身份/目录，测试不通过CLI参数覆盖这些安全边界。
Assert-WorkerServiceRegistration $name $program -RequireAutomatic
Assert-WorkerColdRecoveryInactive $data
Suspend-WorkerAutomaticCleanup $program $name
$service=New-WorkerServiceOperations $name $program
$verification=@{Development=$AllowDevelopmentPackage;AllowInstalledDevelopmentPackage=$AllowInstalledDevelopmentPackage}
if($PluginUpdate){$verification.PluginUpdate=$PluginUpdate}
if($ExpectedManifestSha256){$verification.ExpectedManifestSha256=$ExpectedManifestSha256}
Invoke-WorkerUpgradeTransaction -Data $data -Program $program -Source $PackageDirectory -Service $service -Publisher $TrustedPublisherThumbprint -StartupTimeoutSeconds $StartupTimeoutSeconds @verification
Write-Output 'Worker升级已确认；保留最近一份旧程序及一致性快照，候选打开数据后禁止旧库覆盖回退。'
