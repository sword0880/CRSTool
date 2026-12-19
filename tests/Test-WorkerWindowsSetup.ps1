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
    [string]$AcceptanceAssembly,
    [string]$ManagedDeployKit,
    [string]$PluginArchive,
    [ValidatePattern('^\d+\.\d+\.\d+)

$ErrorActionPreference = 'Stop'
if ($PluginArchive -and -not $ExpectedPluginVersion) { throw 'PluginArchive requires ExpectedPluginVersion.' }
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
        # C# 安装管理器统一使用专属 Worker 服务 SID 管理程序和数据目录权限。
        $expectedSid = $serviceSid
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
    if (-not $ManagerPath) { throw 'Windows setup acceptance requires the C# installer manager.' }
    & $ManagerPath deploy-archive $PreviousArchive --archive-sha256 $PreviousArchiveSha256 --register-manager true
    if ($LASTEXITCODE -ne 0) { throw 'C# manager failed to install the previous Worker baseline.' }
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
        $installedManager = Join-Path (Split-Path -Parent $program) 'WorkerInstaller/CRS.Installer.Windows.exe'
        & $installedManager recover ResumeConfirmed
        if ($LASTEXITCODE -ne 0) { throw 'C# manager could not resume the confirmed Worker release.' }
        Assert-InstalledWorker $Version
        Invoke-Acceptance @('--isolated-fact-read', $pipe, $fact)
        'PASS SQLCipher migration preserved the old data and C# recovery resumed the confirmed journal.'
    }

    $downgradeLog = Invoke-TestSetup $PreviousSetupPath 'worker-downgrade.log' 7
    if (-not (Select-String -LiteralPath $downgradeLog -SimpleMatch 'CRS Worker deployment exited with code 1.' -Quiet)) {
        throw '安装日志没有记录部署脚本的失败。'
    }
    Assert-InstalledWorker $Version
    'PASS 安装程序拒绝降级并保留当前健康服务。'
} else {
    'PASS 安装程序在空环境完成首装。'
    if ($ManagerPath) {
        # Simulate the durable state left by a first-install health failure on this isolated runner.
        $firstPath = Join-Path $data 'maintenance/installation.json'
        $first = Get-Content -LiteralPath $firstPath -Raw | ConvertFrom-Json
        if ($first.Stage -ne 'Committed' -or $first.PreviousVersion -ne '' -or -not $first.NewFactsPossible) {
            throw 'Initial install journal did not record a committed data-write boundary.'
        }
        $firstId = ([Guid]$first.TransactionId).ToString('N')
        Stop-Service -Name $name
        (Get-Service -Name $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(35))
        Set-Service -Name $name -StartupType Disabled
        $first.Stage = 'NeedsManualRepair'
        $first.FailureCode = 'SyntheticHealthFailure'
        $first.UpdatedAt = [DateTimeOffset]::UtcNow.ToString('O')
        $first | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $firstPath -Encoding utf8NoBOM
        $installedManager = Join-Path (Split-Path -Parent $program) 'WorkerInstaller/CRS.Installer.Windows.exe'
        $staleOutput = & $installedManager recover-first-install --transaction-id ([Guid]::NewGuid().ToString('N')) --expected-stage NeedsManualRepair
        $staleExit = $LASTEXITCODE
        $staleText = $staleOutput -join [Environment]::NewLine
        $staleText | Out-Host
        if ($staleExit -eq 0 -or $staleText -notmatch 'First-install recovery selection is stale' -or
            (Get-Service -Name $name).Status -ne 'Stopped' -or (Get-Service -Name $name).StartType -ne 'Disabled') {
            throw "Stale first-install recovery must reject the transaction without changing the stopped service. Exit: $staleExit; response: $staleText"
        }
        $recoveryOutput = & $installedManager recover-first-install --transaction-id $firstId --expected-stage NeedsManualRepair
        $recoveryExit = $LASTEXITCODE
        $recoveryText = $recoveryOutput -join [Environment]::NewLine
        $recoveryText | Out-Host
        if ($recoveryExit -ne 0) {
            throw "Dedicated first-install recovery failed. Exit: $recoveryExit; response: $recoveryText"
        }
        $resumed = Get-Content -LiteralPath $firstPath -Raw | ConvertFrom-Json
        if ($resumed.Stage -ne 'Committed' -or ([Guid]$resumed.TransactionId).ToString('N') -ne $firstId -or
            $resumed.FailureCode -or (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) {
            throw 'First-install recovery did not commit the original generation or preserve its key.'
        }
        Assert-InstalledWorker $Version
        'PASS installed C# manager resumed a synthetic first-install failure via real SCM and health probe.'
    }
}
$null = Invoke-TestSetup $SetupPath 'worker-repeat-install.log' 0
Assert-InstalledWorker $Version
if ((Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) { throw '重复运行更换了服务密钥。' }
'PASS 重复运行通过服务健康检查并保留密钥。'

if ($ManagedDeployKit) {
    $installedManager = Join-Path (Split-Path -Parent $program) 'WorkerInstaller/CRS.Installer.Windows.exe'
    if ((Get-FileHash -LiteralPath $installedManager).Hash -ne (Get-FileHash -LiteralPath $ManagerPath).Hash) {
        throw '向导安装的共享管理器与构建载荷不一致。'
    }
    $kit = Join-Path $env:RUNNER_TEMP 'managed-deploy-kit'
    [IO.Compression.ZipFile]::ExtractToDirectory($ManagedDeployKit, $kit)
    $kitManager = Join-Path $kit 'installer/CRS.Installer.Windows.exe'
    $archive = Join-Path $kit 'worker/Worker.zip'
    $scriptExtensions = @('.ps1','.psm1','.psd1','.ps1xml','.psc1','.pssc','.psrc','.cmd','.bat','.sh')
    Assert-WorkerNoDeploymentScripts $program
    Assert-WorkerNoDeploymentScripts (Split-Path -Parent $installedManager)
    Assert-WorkerNoDeploymentScripts $kit
    $entries = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $scripts = @($entries.Entries | Where-Object { [IO.Path]::GetExtension($_.FullName) -in $scriptExtensions })
        if ($scripts.Count -or @(Get-ChildItem -LiteralPath $kit -Recurse -File | Where-Object Extension -in $scriptExtensions).Count) {
            throw '部署工具包或嵌套 Worker ZIP 仍包含维护脚本。'
        }
    } finally { $entries.Dispose() }
    $digest = (Get-FileHash -LiteralPath $archive).Hash
    & $kitManager deploy-archive $archive --archive-sha256 ('0' * 64) --verify-only true
    if ($LASTEXITCODE -ne 2) { throw '管理器没有拒绝错误的 ZIP 摘要。' }
    & $kitManager deploy-archive $archive --archive-sha256 $digest --register-manager true
    if ($LASTEXITCODE -ne 0) { throw '离线部署工具包重复部署失败。' }
    Assert-InstalledWorker $Version
    'PASS 正式部署包只使用 C# 管理器完成文件核验和重复部署。'

    if ($PluginArchive) {
        $hash = (Get-FileHash -LiteralPath $PluginArchive).Hash
        & $installedManager plugin-archive $PluginArchive --archive-sha256 $hash --plugin crs.xueqiu-watch --verify-only true
        if ($LASTEXITCODE -ne 0) { throw '插件增量发行校验失败。' }
        & $installedManager plugin-archive $PluginArchive --archive-sha256 $hash --plugin crs.xueqiu-watch
        if ($LASTEXITCODE -ne 0 -or (Read-WorkerUpgrade $data).Stage -ne 'Committed') {
            throw '插件增量升级未提交。'
        }
        $activePlugin = Get-WorkerPluginIndex $program 'crs.xueqiu-watch'
        if ($activePlugin.Entry.version -ne $ExpectedPluginVersion -or (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) {
            throw '插件版本或保留密钥不符。'
        }
        & (Get-WorkerChild $program 'CRS.Worker.Service.exe') --health-probe
        if ($LASTEXITCODE -ne 0) { throw '插件增量升级后 Worker 健康检查失败。' }
        $pluginJournal = Read-WorkerUpgrade $data
        $pluginScope = Get-Content -LiteralPath (Join-Path $data ("maintenance/plugin-" + $pluginJournal.Id + ".json")) -Raw | ConvertFrom-Json
        if ($pluginScope.PluginId -ne 'crs.xueqiu-watch' -or $pluginScope.CandidatePluginVersion -ne $ExpectedPluginVersion) {
            throw 'Plugin update recovery identity was not retained across Worker startup.'
        }
        & $installedManager recover-plugin ResumeConfirmed --plugin crs.national-team --transaction-id $pluginJournal.Id --expected-stage Committed
        if ($LASTEXITCODE -eq 0 -or (Get-Service -Name $name).Status -ne 'Running') {
            throw 'Wrong-plugin recovery must reject before stopping the Worker service.'
        }
        & $installedManager recover-plugin ResumeConfirmed --plugin crs.xueqiu-watch --transaction-id $pluginJournal.Id --expected-stage Committed
        if ($LASTEXITCODE -ne 0 -or (Read-WorkerUpgrade $data).Stage -ne 'Committed' -or
            (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash -or (Get-Service -Name $name).Status -ne 'Running') {
            throw 'Dedicated plugin recovery failed to resume the confirmed generation.'
        }
        Assert-WorkerNoDeploymentScripts $program
        'PASS 共享管理器完成独立插件更新和按插件身份恢复。'
    }
}
)][string]$ExpectedPluginVersion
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
        # C# 安装管理器统一使用专属 Worker 服务 SID 管理程序和数据目录权限。
        $expectedSid = $serviceSid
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
    if (-not $ManagerPath) { throw 'Windows setup acceptance requires the C# installer manager.' }
    & $ManagerPath deploy-archive $PreviousArchive --archive-sha256 $PreviousArchiveSha256 --register-manager true
    if ($LASTEXITCODE -ne 0) { throw 'C# manager failed to install the previous Worker baseline.' }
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
        $installedManager = Join-Path (Split-Path -Parent $program) 'WorkerInstaller/CRS.Installer.Windows.exe'
        & $installedManager recover ResumeConfirmed
        if ($LASTEXITCODE -ne 0) { throw 'C# manager could not resume the confirmed Worker release.' }
        Assert-InstalledWorker $Version
        Invoke-Acceptance @('--isolated-fact-read', $pipe, $fact)
        'PASS SQLCipher migration preserved the old data and C# recovery resumed the confirmed journal.'
    }

    $downgradeLog = Invoke-TestSetup $PreviousSetupPath 'worker-downgrade.log' 7
    if (-not (Select-String -LiteralPath $downgradeLog -SimpleMatch 'CRS Worker deployment exited with code 1.' -Quiet)) {
        throw '安装日志没有记录部署脚本的失败。'
    }
    Assert-InstalledWorker $Version
    'PASS 安装程序拒绝降级并保留当前健康服务。'
} else {
    'PASS 安装程序在空环境完成首装。'
    if ($ManagerPath) {
        # Simulate the durable state left by a first-install health failure on this isolated runner.
        $firstPath = Join-Path $data 'maintenance/installation.json'
        $first = Get-Content -LiteralPath $firstPath -Raw | ConvertFrom-Json
        if ($first.Stage -ne 'Committed' -or $first.PreviousVersion -ne '' -or -not $first.NewFactsPossible) {
            throw 'Initial install journal did not record a committed data-write boundary.'
        }
        $firstId = ([Guid]$first.TransactionId).ToString('N')
        Stop-Service -Name $name
        (Get-Service -Name $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(35))
        Set-Service -Name $name -StartupType Disabled
        $first.Stage = 'NeedsManualRepair'
        $first.FailureCode = 'SyntheticHealthFailure'
        $first.UpdatedAt = [DateTimeOffset]::UtcNow.ToString('O')
        $first | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $firstPath -Encoding utf8NoBOM
        $installedManager = Join-Path (Split-Path -Parent $program) 'WorkerInstaller/CRS.Installer.Windows.exe'
        $staleOutput = & $installedManager recover-first-install --transaction-id ([Guid]::NewGuid().ToString('N')) --expected-stage NeedsManualRepair
        $staleExit = $LASTEXITCODE
        $staleText = $staleOutput -join [Environment]::NewLine
        $staleText | Out-Host
        if ($staleExit -eq 0 -or $staleText -notmatch 'First-install recovery selection is stale' -or
            (Get-Service -Name $name).Status -ne 'Stopped' -or (Get-Service -Name $name).StartType -ne 'Disabled') {
            throw "Stale first-install recovery must reject the transaction without changing the stopped service. Exit: $staleExit; response: $staleText"
        }
        $recoveryOutput = & $installedManager recover-first-install --transaction-id $firstId --expected-stage NeedsManualRepair
        $recoveryExit = $LASTEXITCODE
        $recoveryText = $recoveryOutput -join [Environment]::NewLine
        $recoveryText | Out-Host
        if ($recoveryExit -ne 0) {
            throw "Dedicated first-install recovery failed. Exit: $recoveryExit; response: $recoveryText"
        }
        $resumed = Get-Content -LiteralPath $firstPath -Raw | ConvertFrom-Json
        if ($resumed.Stage -ne 'Committed' -or ([Guid]$resumed.TransactionId).ToString('N') -ne $firstId -or
            $resumed.FailureCode -or (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) {
            throw 'First-install recovery did not commit the original generation or preserve its key.'
        }
        Assert-InstalledWorker $Version
        'PASS installed C# manager resumed a synthetic first-install failure via real SCM and health probe.'
    }
}
$null = Invoke-TestSetup $SetupPath 'worker-repeat-install.log' 0
Assert-InstalledWorker $Version
if ((Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) { throw '重复运行更换了服务密钥。' }
'PASS 重复运行通过服务健康检查并保留密钥。'

if ($ManagedDeployKit) {
    $installedManager = Join-Path (Split-Path -Parent $program) 'WorkerInstaller/CRS.Installer.Windows.exe'
    if ((Get-FileHash -LiteralPath $installedManager).Hash -ne (Get-FileHash -LiteralPath $ManagerPath).Hash) {
        throw '向导安装的共享管理器与构建载荷不一致。'
    }
    $kit = Join-Path $env:RUNNER_TEMP 'managed-deploy-kit'
    [IO.Compression.ZipFile]::ExtractToDirectory($ManagedDeployKit, $kit)
    $kitManager = Join-Path $kit 'installer/CRS.Installer.Windows.exe'
    $archive = Join-Path $kit 'worker/Worker.zip'
    $scriptExtensions = @('.ps1','.psm1','.psd1','.cmd','.bat')
    $entries = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $scripts = @($entries.Entries | Where-Object { [IO.Path]::GetExtension($_.FullName) -in $scriptExtensions })
        if ($scripts.Count -or @(Get-ChildItem -LiteralPath $kit -Recurse -File | Where-Object Extension -in $scriptExtensions).Count) {
            throw '部署工具包或嵌套 Worker ZIP 仍包含维护脚本。'
        }
    } finally { $entries.Dispose() }
    $digest = (Get-FileHash -LiteralPath $archive).Hash
    & $kitManager deploy-archive $archive --archive-sha256 ('0' * 64) --verify-only true
    if ($LASTEXITCODE -ne 2) { throw '管理器没有拒绝错误的 ZIP 摘要。' }
    & $kitManager deploy-archive $archive --archive-sha256 $digest --register-manager true
    if ($LASTEXITCODE -ne 0) { throw '离线部署工具包重复部署失败。' }
    Assert-InstalledWorker $Version
    'PASS 正式部署包只使用 C# 管理器完成文件核验和重复部署。'

    if ($PluginArchive) {
        $hash = (Get-FileHash -LiteralPath $PluginArchive).Hash
        & $installedManager plugin-archive $PluginArchive --archive-sha256 $hash --plugin crs.xueqiu-watch --verify-only true
        if ($LASTEXITCODE -ne 0) { throw '插件增量发行校验失败。' }
        & $installedManager plugin-archive $PluginArchive --archive-sha256 $hash --plugin crs.xueqiu-watch
        if ($LASTEXITCODE -ne 0 -or (Read-WorkerUpgrade $data).Stage -ne 'Committed') {
            throw '插件增量升级未提交。'
        }
        $activePlugin = Get-WorkerPluginIndex $program 'crs.xueqiu-watch'
        if ($activePlugin.Entry.version -ne '1.0.3' -or (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) {
            throw '插件版本或保留密钥不符。'
        }
        & (Get-WorkerChild $program 'CRS.Worker.Service.exe') --health-probe
        if ($LASTEXITCODE -ne 0) { throw '插件增量升级后 Worker 健康检查失败。' }
        $pluginJournal = Read-WorkerUpgrade $data
        $pluginScope = Get-Content -LiteralPath (Join-Path $data ("maintenance/plugin-" + $pluginJournal.Id + ".json")) -Raw | ConvertFrom-Json
        if ($pluginScope.PluginId -ne 'crs.xueqiu-watch' -or $pluginScope.CandidatePluginVersion -ne '1.0.3') {
            throw 'Plugin update recovery identity was not retained across Worker startup.'
        }
        & $installedManager recover-plugin ResumeConfirmed --plugin crs.national-team --transaction-id $pluginJournal.Id --expected-stage Committed
        if ($LASTEXITCODE -eq 0 -or (Get-Service -Name $name).Status -ne 'Running') {
            throw 'Wrong-plugin recovery must reject before stopping the Worker service.'
        }
        & $installedManager recover-plugin ResumeConfirmed --plugin crs.xueqiu-watch --transaction-id $pluginJournal.Id --expected-stage Committed
        if ($LASTEXITCODE -ne 0 -or (Read-WorkerUpgrade $data).Stage -ne 'Committed' -or
            (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash -or (Get-Service -Name $name).Status -ne 'Running') {
            throw 'Dedicated plugin recovery failed to resume the confirmed generation.'
        }
        'PASS 共享管理器完成独立插件更新和按插件身份恢复。'
    }
}
