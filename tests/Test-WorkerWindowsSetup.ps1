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
    [string]$CandidateManifestSha256,
    [string]$ManagerPath,
    [string]$CandidatePackage,
    [string]$AcceptanceAssembly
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
        # Legacy setup grants program read access to LocalService. The data ACL always uses the service SID.
        $expectedSid = if ($directory -eq $program -and -not ($ManagerPath -and $ExpectedVersion -eq $Version)) {
            [Security.Principal.SecurityIdentifier]::new('S-1-5-19')
        } else { $serviceSid }
        $serviceRule = @($rules | Where-Object IdentityReference -eq $expectedSid)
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

function Invoke-Acceptance([string[]]$Arguments) {
    & dotnet $AcceptanceAssembly @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'Windows Installer acceptance helper failed.' }
}

if ($PreviousArchive) {
    & (Join-Path $tools 'Deploy-WorkerWindows.ps1') -ArchivePath $PreviousArchive -Version $PreviousVersion `
        -ArchiveSha256 $PreviousArchiveSha256 | Out-Host
    Assert-InstalledWorker $PreviousVersion
    $previousKeyHash = (Get-FileHash -LiteralPath $key).Hash
    if ($ManagerPath) {
        $pipe = 'CRS.Worker.Service.v2'
        $fact = Invoke-Acceptance @('--isolated-fact-create', $pipe) | Select-Object -Last 1
        if ($fact -notmatch '^[a-f0-9]{32}$') { throw 'Worker did not write the baseline execution.' }
        & dotnet $AcceptanceAssembly --windows-installer-acceptance interrupt $CandidatePackage $CandidateManifestSha256
        $interruptExit = $LASTEXITCODE
        $interrupted = Read-WorkerUpgrade $data
        $service = Get-Service -Name $name
        if ($interruptExit -eq 0 -or $interrupted.Stage -ne 'Staged' -or $interrupted.NewFactsPossible -or
            $service.Status -ne 'Stopped' -or $service.StartType -ne 'Disabled' -or (Test-Path -LiteralPath $program)) {
            throw 'The real service was not safely stopped at the program-rename interruption.'
        }
        & $ManagerPath recover RestorePrevious
        if ($LASTEXITCODE -ne 0 -or (Read-WorkerUpgrade $data).Stage -ne 'RolledBack') {
            throw 'The C# manager did not restore and confirm the previous program.'
        }
        Assert-InstalledWorker $PreviousVersion
        Invoke-Acceptance @('--isolated-fact-read', $pipe, $fact)
        'PASS C# recovered from forced exit after the real SCM stop and program rename.'

        Stop-Service -Name $name
        (Get-Service -Name $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(35))
        Invoke-Acceptance @('--windows-installer-acceptance', 'seed')
        $policy = Join-Path $data 'plugins/crs.national-team/data/source-policy.db'
        $originalPolicyHash = (Get-FileHash -LiteralPath $policy).Hash
    }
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
    if ($ManagerPath) {
        Invoke-Acceptance @('--isolated-fact-read', $pipe, $fact)
        Invoke-Acceptance @('--windows-installer-acceptance', 'verify-migration', $journal.Id, $originalPolicyHash)
        if ($journal.StorageMigrationReceiptHash -notmatch '^[a-f0-9]{64}$') {
            throw 'The committed journal has no Worker migration receipt.'
        }
        & (Join-Path $tools 'Recover-Service.ps1') -Action ResumeConfirmed -UseRecordedManifestHashes | Out-Host
        Assert-InstalledWorker $Version
        Invoke-Acceptance @('--isolated-fact-read', $pipe, $fact)
        'PASS SQLCipher migration preserved the old data and the legacy recovery entry read the C# journal.'
    }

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
