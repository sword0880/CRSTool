#Requires -Version 7.4
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SetupPath,
    [Parameter(Mandatory)][string]$Version,
    [string]$PreviousArchive,
    [string]$PreviousVersion,
    [string]$PreviousArchiveSha256,
    [string]$PreviousSetupPath,
    [string]$CandidateManifestSha256
)

$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw '此测试需要隔离的 GitHub 托管 Windows Runner。'
}
$name = 'CRSBackgroundService'
$program = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'CRS/Background'
$data = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'CRS/Background'
if ((Get-Service -Name $name -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $program) -or
    (Test-Path -LiteralPath $data)) {
    throw '安装测试需要空的 Worker 环境。'
}
$tools = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/background'
Import-Module (Join-Path $tools 'WorkerMaintenance.psm1') -Force
Import-Module (Join-Path $tools 'WorkerUpgradeTransaction.psm1') -Force
$key = Join-Path $data 'service-key.dpapi'

function Assert-InstalledWorker([string]$ExpectedVersion) {
    $manifest = Get-WorkerChild $program 'release.json'
    $expectedHash = if ($ExpectedVersion -eq $Version -and $CandidateManifestSha256) {
        $CandidateManifestSha256
    } else { (Get-FileHash -LiteralPath $manifest).Hash }
    $release = Test-WorkerPackage $program -ExpectedManifestSha256 $expectedHash
    if ($release.version -ne $ExpectedVersion -or (Get-Service -Name $name).Status -ne 'Running') {
        throw "预期 Worker $ExpectedVersion 已安装并正常运行。"
    }
    Assert-WorkerServiceRegistration $name $program -RequireAutomatic
    $serviceSid = ([Security.Principal.NTAccount]::new('NT SERVICE', $name)).Translate([Security.Principal.SecurityIdentifier])
    foreach ($directory in @($program, $data)) {
        $acl = Get-Acl -LiteralPath $directory
        $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
        $serviceRule = @($rules | Where-Object IdentityReference -eq $serviceSid)
        $writeData = [Security.AccessControl.FileSystemRights]::WriteData
        if (-not $acl.AreAccessRulesProtected -or $serviceRule.Count -ne 1 -or
            [bool]($serviceRule[0].FileSystemRights -band $writeData) -ne ($directory -eq $data)) {
            throw "Worker service SID permissions are incorrect for $directory."
        }
    }
    & (Get-WorkerChild $program 'CRS.Worker.Service.exe') --health-probe
    if ($LASTEXITCODE -ne 0) { throw 'Worker 健康检查未通过。' }
}

function Invoke-TestSetup([string]$Path, [string]$LogName, [int]$ExpectedExitCode) {
    $log = Join-Path $env:RUNNER_TEMP $LogName
    $process = Start-Process -FilePath (Resolve-Path -LiteralPath $Path).Path -WindowStyle Hidden -Wait -PassThru `
        -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"")
    try {
        if ($process.ExitCode -ne $ExpectedExitCode) {
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 70 | Out-Host }
            throw "安装程序返回 $($process.ExitCode)，预期 $ExpectedExitCode。"
        }
    } finally { $process.Dispose() }
    return $log
}

if ($PreviousArchive) {
    & (Join-Path $tools 'Deploy-WorkerWindows.ps1') -ArchivePath $PreviousArchive -Version $PreviousVersion `
        -ArchiveSha256 $PreviousArchiveSha256 | Out-Host
    Assert-InstalledWorker $PreviousVersion
    $previousKeyHash = (Get-FileHash -LiteralPath $key).Hash
}

$null = Invoke-TestSetup $SetupPath 'worker-install.log' 0
Assert-InstalledWorker $Version
$installedKeyHash = (Get-FileHash -LiteralPath $key).Hash
if ($PreviousArchive) {
    $journal = Read-WorkerUpgrade $data
    if ($journal.Stage -ne 'Committed' -or $journal.PreviousVersion -ne $PreviousVersion -or
        $journal.CandidateVersion -ne $Version -or $installedKeyHash -ne $previousKeyHash) {
        throw '升级事务或原服务密钥校验失败。'
    }
    'PASS 安装程序从上一发行升级，事务已提交，服务密钥保留。'

    $downgradeLog = Invoke-TestSetup $PreviousSetupPath 'worker-downgrade.log' 7
    if (-not (Select-String -LiteralPath $downgradeLog -SimpleMatch 'CRS Worker deployment exited with code 1.' -Quiet)) {
        throw '安装日志没有记录部署脚本的失败。'
    }
    Assert-InstalledWorker $Version
    'PASS 安装程序拒绝降级并保留当前健康服务。'
} else {
    'PASS 安装程序在空环境完成首装。'
}
$null = Invoke-TestSetup $SetupPath 'worker-repeat-install.log' 0
Assert-InstalledWorker $Version
if ((Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) { throw '重复运行更换了服务密钥。' }
'PASS 重复运行通过服务健康检查并保留密钥。'
