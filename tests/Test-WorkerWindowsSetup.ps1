#Requires -Version 7.4
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SetupPath,
    [Parameter(Mandatory)][string]$Version,
    [string]$PreviousArchive,
    [string]$PreviousVersion,
    [string]$PreviousArchiveSha256,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$PreviousManifestSha256,
    [string]$PreviousSetupPath,
    [switch]$SkipLegacyMigration,
    [string]$CandidateManifestSha256,
    [string]$ManagerPath,
    [string]$CandidatePackage,
    [string]$AcceptanceAssembly,
    [string]$ManagedDeployKit,
    [string]$PluginArchive,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$ExpectedPluginVersion
)

$ErrorActionPreference = 'Stop'
if ($PluginArchive -and -not $ExpectedPluginVersion) { throw 'PluginArchive requires ExpectedPluginVersion.' }
# Both the release audit and upgrade CI exercise real database facts. Fail before
# touching SCM or the filesystem rather than invoking dotnet with an empty DLL path.
if ($PreviousArchive -or $ManagedDeployKit) {
    if (-not $AcceptanceAssembly -or -not (Test-Path -LiteralPath $AcceptanceAssembly -PathType Leaf)) {
        throw 'Windows Worker acceptance requires a built CRS.Tests.Background.dll via -AcceptanceAssembly.'
    }
    $AcceptanceAssembly = (Resolve-Path -LiteralPath $AcceptanceAssembly).Path
}
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw '此测试需要隔离的 GitHub 托管 Windows Runner。'
}
$name = 'CRSBackgroundService'
$program = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'CRS/Background'
$data = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'CRS/Background'
function Get-TestServiceSnapshot {
    $controller = [System.ServiceProcess.ServiceController]::new($name)
    try { [pscustomobject]@{ Status = $controller.Status; StartType = $controller.StartType } }
    finally { $controller.Dispose() }
}
function Get-TestScmState {
    $PSNativeCommandUseErrorActionPreference = $false
    $output = & sc.exe query $name
    switch ($LASTEXITCODE) {
        1060 { return 'Missing' }
        1072 { return 'MarkedForDeletion' }
        0 { return (Get-TestServiceSnapshot).Status.ToString() }
        default { throw "SCM query failed ($LASTEXITCODE): $($output -join ' ')" }
    }
}
function Stop-TestWorker {
    $controller = [System.ServiceProcess.ServiceController]::new($name)
    try {
        if ($controller.Status -ne 'Stopped') { $controller.Stop() }
        $controller.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(35))
    } finally { $controller.Dispose() }
}
if ((Get-TestScmState) -ne 'Missing' -or (Test-Path -LiteralPath $program) -or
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
    } elseif ($ExpectedVersion -eq $PreviousVersion -and $PreviousManifestSha256) {
        $PreviousManifestSha256
    } else { (Get-FileHash -LiteralPath $manifest).Hash }
    $release = Test-WorkerPackage $program -ExpectedManifestSha256 $expectedHash
    if ($release.version -ne $ExpectedVersion -or (Get-TestServiceSnapshot).Status -ne 'Running') {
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
    $timeoutSeconds = 120
    $log = Join-Path $env:RUNNER_TEMP $LogName
    $process = Start-Process -FilePath (Resolve-Path -LiteralPath $Path).Path -WindowStyle Hidden -PassThru `
        -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"")
    try {
        if (-not $process.WaitForExit($timeoutSeconds * 1000)) {
            Write-Warning "安装程序执行超过 $timeoutSeconds 秒，尝试终止进程树。"
            try {
                $process.Kill($true)
                if (-not $process.WaitForExit(5000)) { Write-Warning '安装程序进程终止等待超时。' }
            } catch { Write-Warning "终止安装进程失败：$($_.Exception.Message)" }
            if (Test-Path -LiteralPath $log) {
                Write-Host '最近 100 行安装日志：'
                Get-Content -LiteralPath $log -Tail 100 -ErrorAction Continue | Out-Host
            }
            throw "安装程序超时（$timeoutSeconds 秒）：$LogName。安装日志：$log"
        }
        if ($process.ExitCode -ne $ExpectedExitCode) {
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 100 | Out-Host }
            throw "安装程序返回 $($process.ExitCode)，预期 $ExpectedExitCode。安装日志：$log"
        }
        if ($ExpectedExitCode -eq 0 -and $Path -eq $SetupPath) {
            $output = Get-Content -LiteralPath $log -Raw
            if ($output -notmatch 'CRS_PROGRESS_V1\|Checking\|\d+' -or
                $output -notmatch 'CRS_PROGRESS_V1\|Completed\|\d+') {
                throw "Setup did not relay the manager's progress protocol: $log"
            }
        }
    } finally { $process.Dispose() }
    return $log
}

function Invoke-Acceptance([string[]]$Arguments) {
    if (-not $AcceptanceAssembly -or -not (Test-Path -LiteralPath $AcceptanceAssembly -PathType Leaf)) {
        throw 'Windows Worker acceptance helper DLL is missing; build CRS.Tests.Background and pass -AcceptanceAssembly.'
    }
    & dotnet $AcceptanceAssembly @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Windows Installer acceptance helper failed (exit $LASTEXITCODE): $($Arguments[0])" }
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
        $service = Get-TestServiceSnapshot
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

        if (-not $SkipLegacyMigration) {
            Stop-TestWorker
            Invoke-Acceptance @('--windows-installer-acceptance', 'seed')
            $policy = Join-Path $data 'plugins/crs.national-team/data/source-policy.db'
            $originalPolicyHash = (Get-FileHash -LiteralPath $policy).Hash
        }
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
        if (-not $SkipLegacyMigration) {
            Invoke-Acceptance @('--windows-installer-acceptance', 'verify-migration', $journal.Id, $originalPolicyHash)
            if ($journal.StorageMigrationReceiptHash -notmatch '^[a-f0-9]{64}$') {
                throw 'The committed journal has no Worker migration receipt.'
            }
        } elseif ($journal.StorageMigrationReceiptHash) {
            throw 'An ordinary patch upgrade unexpectedly performed a legacy storage migration.'
        }
        $installedManager = Join-Path (Split-Path -Parent $program) 'WorkerInstaller/CRS.Installer.Windows.exe'
        & $installedManager recover ResumeConfirmed
        if ($LASTEXITCODE -ne 0) { throw 'C# manager could not resume the confirmed Worker release.' }
        Assert-InstalledWorker $Version
        Invoke-Acceptance @('--isolated-fact-read', $pipe, $fact)
        'PASS Worker upgrade preserved data and C# recovery resumed the confirmed journal.'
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
        Stop-TestWorker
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
            (Get-TestServiceSnapshot).Status -ne 'Stopped' -or (Get-TestServiceSnapshot).StartType -ne 'Disabled') {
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

if ($ManagerPath) {
    # Only the real LocalService Worker may connect. Never simulate its identity from the elevated test process.
    $agent = Get-CimInstance Win32_Service -Filter "Name='CRSUpdateAgent'"
    $worker = Get-CimInstance Win32_Service -Filter "Name='CRSBackgroundService'"
    $expectedAgent = '"' + (Join-Path (Split-Path -Parent $program) 'WorkerInstaller\CRS.Installer.Windows.exe') + '" --update-agent'
    if ($agent.State -ne 'Running' -or $agent.StartName -ne 'LocalSystem' -or $agent.PathName -ne $expectedAgent -or
        $worker.StartName -ne 'NT AUTHORITY\LocalService' -or $worker.ProcessId -eq $agent.ProcessId) {
        throw 'Worker/agent SCM registration, identity or isolation check failed.'
    }
    $limit = [DateTimeOffset]::UtcNow.AddSeconds(75)
    do {
        $probe = & (Get-WorkerChild $program 'CRS.Worker.Service.exe') --health-probe
        if ($LASTEXITCODE -ne 0) { throw 'Worker stopped during agent handshake.' }
        $health = ($probe -join "`n" | ConvertFrom-Json).Health
        if ($health.PluginActivation.State -eq 'AgentReady' -and $health.ProcessId -eq $worker.ProcessId) { break }
        if ([DateTimeOffset]::UtcNow -ge $limit) { throw "Worker agent handshake failed: $($health.PluginActivation.State)" }
        Start-Sleep -Seconds 2
    } while ($true)
    'PASS actual LocalService Worker authenticated its independent Windows update agent.'
    $foreign = [IO.Pipes.NamedPipeClientStream]::new('.', 'CRS.Update.Agent.v1', [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Identification)
    try {
        try {
            $foreign.Connect(3000)
            $foreign.WriteByte(5)
            $probeResult = [byte[]]::new(1)
            $read = $foreign.ReadAsync($probeResult, 0, 1)
            $received = $read.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()
            if ($received -ne 0 -and $probeResult[0] -ne 3) { throw 'Agent accepted a caller outside the SCM Worker process.' }
        } catch [UnauthorizedAccessException] {
            # Preferred denial by the service SID ACL.
        } catch [IO.IOException] {
            if (($_.Exception.HResult -band 65535) -notin @(109, 232, 233)) { throw }
        }
    } finally { $foreign.Dispose() }
    if ((Get-Service -Name CRSUpdateAgent).Status -ne 'Running') { throw 'Agent stopped after an unauthorized connection.' }
    'PASS elevated test process cannot impersonate the Worker to the agent.'
}

if ($ManagedDeployKit) {
    $installedManager = Join-Path (Split-Path -Parent $program) 'WorkerInstaller/CRS.Installer.Windows.exe'
    if ((Get-FileHash -LiteralPath $installedManager).Hash -ne (Get-FileHash -LiteralPath $ManagerPath).Hash) {
        throw '向导安装的共享管理器与构建载荷不一致。'
    }
    if ($env:PINNED_SCM -eq 'true') {
        # 仅在通过空机检查的一次性验收环境中，调用真实卸载入口并重装同一发行。
        $retained = Invoke-Acceptance @('--isolated-fact-create', 'CRS.Worker.Service.v2') | Select-Object -Last 1
        if ($retained -notmatch '^[a-f0-9]{32}$') { throw 'Missing pre-uninstall record.' }
        & $installedManager uninstall
        if ($LASTEXITCODE -ne 0) { throw 'Worker uninstall failed.' }
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
        do {
            $removed = (Get-TestScmState) -eq 'Missing' -and
                !(Get-CimInstance Win32_Service -Filter "Name='CRSUpdateAgent'" -ErrorAction Stop)
            if ($removed) { break }
            Start-Sleep -Milliseconds 500
        } while ([DateTimeOffset]::UtcNow -lt $deadline)
        if (!$removed -or (Test-Path -LiteralPath $program) -or
            !(Test-Path -LiteralPath (Join-Path $data 'scheduler-config.db') -PathType Leaf) -or
            (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) {
            throw 'Uninstall did not remove both services and program while retaining data and key.'
        }
        $null = Invoke-TestSetup $SetupPath 'worker-reinstall.log' 0
        Assert-InstalledWorker $Version
        if ((Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash -or
            (Get-Service -Name CRSUpdateAgent).Status -ne 'Running') {
            throw 'Reinstall replaced the service key or failed to restore the agent.'
        }
        Invoke-Acceptance @('--isolated-fact-read', 'CRS.Worker.Service.v2', $retained)
        if ($PreviousArchive) { Invoke-Acceptance @('--isolated-fact-read', $pipe, $fact) }
        Write-Host 'PASS SCM uninstall and same-manifest reinstall retained encrypted records and key.'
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

    # Same-release repair is independent of any historical GitHub asset. Run the
    # real Setup EXE on a disposable runner, not a mock SCM or a repair script.
    if (-not $PreviousArchive) {
        foreach ($fault in @('missing-program', 'damaged-payload', 'missing-service', 'missing-program-and-service')) {
            Write-Host "Testing real Worker repair: $fault"
            if ($fault -eq 'missing-program-and-service') {
                $repairFact = Invoke-Acceptance @('--isolated-fact-create', 'CRS.Worker.Service.v2') | Select-Object -Last 1
                if ($repairFact -notmatch '^[a-f0-9]{32}$') { throw 'Combined repair baseline fact creation failed.' }
            }
            Stop-TestWorker
            $database = Join-Path $data 'scheduler-config.db'
            $databaseHash = (Get-FileHash -LiteralPath $database).Hash

            if ($fault -in @('missing-service', 'missing-program-and-service')) {
                & sc.exe delete $name
                if ($LASTEXITCODE -ne 0) { throw "Failed to remove isolated SCM registration: $fault" }
                $deadline = [Diagnostics.Stopwatch]::StartNew()
                $lastState = ''
                do {
                    $state = Get-TestScmState
                    if ($state -ne $lastState) { Write-Host "SCM deletion state: $state ($fault)"; $lastState = $state }
                    if ($state -eq 'Missing') { break }
                    Start-Sleep -Milliseconds 500
                } while ($deadline.Elapsed.TotalSeconds -lt 30)
                if ($state -ne 'Missing') { throw "SCM registration deletion timed out: $fault; last state=$state" }
            }
            if ($fault -in @('missing-program', 'missing-program-and-service')) {
                Remove-Item -LiteralPath $program -Recurse -Force
                if (Test-Path -LiteralPath $program) { throw "Program directory still exists: $fault" }
            } elseif ($fault -eq 'damaged-payload') {
                Remove-Item -LiteralPath (Join-Path $program 'release.json') -Force
            }

            if ($fault -eq 'missing-program-and-service') {
                # Without the surviving trusted journal, the existing data/key
                # must not be mistaken for a brand-new Worker installation.
                $journalPath = Join-Path $data 'maintenance/installation.json'
                $savedJournal = Join-Path $env:RUNNER_TEMP 'worker-repair-saved-journal.json'
                Move-Item -LiteralPath $journalPath -Destination $savedJournal
                try {
                    $rejectedLog = Invoke-TestSetup $SetupPath 'worker-repair-no-history.log' 7
                    if (-not (Select-String -LiteralPath $rejectedLog -SimpleMatch 'Worker recovery refused: explicit original version or recovery consent is required.' -Quiet)) {
                        throw 'Missing recovery rejection diagnostic.'
                    }
                    if ((Test-Path -LiteralPath $program) -or
                        (Get-TestScmState) -ne 'Missing' -or
                        (Get-FileHash -LiteralPath $database).Hash -ne $databaseHash -or
                        (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) {
                        throw 'Unconfirmed Worker repair changed existing data or installed a new generation.'
                    }
                } finally {
                    Move-Item -LiteralPath $savedJournal -Destination $journalPath
                }
            }

            if ($fault -eq 'missing-program-and-service' -and
                ((Test-Path -LiteralPath $program) -or (Get-TestScmState) -ne 'Missing' -or
                 (Get-FileHash -LiteralPath $database).Hash -ne $databaseHash -or
                 (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash)) {
                throw 'Combined repair preconditions or retained data integrity failed.'
            }
            $null = Invoke-TestSetup $SetupPath "worker-repair-$fault.log" 0
            Assert-InstalledWorker $Version
            $repair = Get-Content -LiteralPath (Join-Path $data 'maintenance/installation.json') -Raw | ConvertFrom-Json
            if (-not $repair.IsRepair -or $repair.Stage -ne 'Committed' -or
                $repair.CandidateManifestSha256 -ne $CandidateManifestSha256 -or
                (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash) {
                throw "Installer did not commit exact-release repair or preserve service key: $fault"
            }
            if ($fault -eq 'missing-program-and-service') {
                Invoke-Acceptance @('--isolated-fact-read', 'CRS.Worker.Service.v2', $repairFact)
                Write-Host 'PASS combined repair retained the original encrypted database fact and key.'
            }
            "PASS real Worker installer repairs $fault and retains service key."
        }
    }

    if ($PluginArchive) {
        $hash = (Get-FileHash -LiteralPath $PluginArchive).Hash
        & $installedManager plugin-archive $PluginArchive --archive-sha256 $hash --plugin crs.xueqiu-watch --verify-only true
        if ($LASTEXITCODE -ne 0) { throw '插件增量发行校验失败。' }
        if ($env:PINNED_SCM -eq 'true') {
            # 先由生产入口预检，再构造占锁条件。仅打开锁被拒时短暂等待，不重跑任何事务。
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while ($true) {
                try {
                    $lock = [Threading.Mutex]::new($false, 'Global\CRS.WorkerWindowsDeployment')
                    break
                } catch {
                    if ($_.Exception.GetBaseException() -isnot [UnauthorizedAccessException] -or
                        $timer.Elapsed.TotalSeconds -ge 10) { throw }
                    Start-Sleep -Milliseconds 200
                }
            }
            $held = $false
            try {
                try { $held = $lock.WaitOne(15000) } catch [Threading.AbandonedMutexException] { $held = $true }
                if (!$held) { throw 'Could not establish the contention fixture.' }
                $argsForProbe = @('plugin-archive', $PluginArchive, '--archive-sha256', $hash,
                    '--plugin', 'crs.xueqiu-watch', '--verify-only', 'true')
                $elapsed = [Diagnostics.Stopwatch]::StartNew()
                $denied = & $installedManager @argsForProbe
                if ($LASTEXITCODE -eq 0 -or ($denied -join ' ') -notmatch 'Another Windows Worker deployment' -or
                    $elapsed.Elapsed.TotalSeconds -lt 9 -or $elapsed.Elapsed.TotalSeconds -gt 30) {
                    throw 'A held deployment lock must cause a bounded refusal before verification.'
                }
                $probe = Start-Process -FilePath $installedManager -ArgumentList $argsForProbe -PassThru -WindowStyle Hidden
                if ($probe.WaitForExit(1500)) { throw 'Contended verification did not wait for the deployment lock.' }
            } finally {
                if ($held) { $lock.ReleaseMutex() }
                $lock.Dispose()
            }
            if (!$probe.WaitForExit(60000) -or $probe.ExitCode -ne 0) { throw 'Verification failed after lock release.' }
            Assert-InstalledWorker $Version
            Write-Host 'PASS SCM deployment lock bounded refusal, transient contention and unchanged Worker.'
        }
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
        $pluginManifestHash = (Get-FileHash -LiteralPath (Join-Path $program 'release.json')).Hash
        $pluginJournal = Read-WorkerUpgrade $data
        $pluginScope = Get-Content -LiteralPath (Join-Path $data ("maintenance/plugin-" + $pluginJournal.Id + ".json")) -Raw | ConvertFrom-Json
        if ($pluginScope.PluginId -ne 'crs.xueqiu-watch' -or $pluginScope.CandidatePluginVersion -ne $ExpectedPluginVersion) {
            throw 'Plugin update recovery identity was not retained across Worker startup.'
        }
        & $installedManager recover-plugin ResumeConfirmed --plugin crs.national-team --transaction-id $pluginJournal.Id --expected-stage Committed
        if ($LASTEXITCODE -eq 0 -or (Get-TestServiceSnapshot).Status -ne 'Running') {
            throw 'Wrong-plugin recovery must reject before stopping the Worker service.'
        }
        & $installedManager recover-plugin ResumeConfirmed --plugin crs.xueqiu-watch --transaction-id $pluginJournal.Id --expected-stage Committed
        if ($LASTEXITCODE -ne 0 -or (Read-WorkerUpgrade $data).Stage -ne 'Committed' -or
            (Get-FileHash -LiteralPath $key).Hash -ne $installedKeyHash -or (Get-TestServiceSnapshot).Status -ne 'Running') {
            throw 'Dedicated plugin recovery failed to resume the confirmed generation.'
        }
        $confirmed = Test-WorkerPackage $program -ExpectedManifestSha256 $pluginManifestHash
        if ($confirmed.version -ne $Version -or $confirmed.xueqiuPluginUpgradeFromSha256 -ne $CandidateManifestSha256) {
            throw 'Recovered plugin is not bound to the candidate Worker.'
        }
        if ($PreviousArchive) { Invoke-Acceptance @('--isolated-fact-read', $pipe, $fact) }
        Write-Host "PASS SCM Worker $Version Xueqiu $ExpectedPluginVersion manifest SHA256 $pluginManifestHash"
        Assert-WorkerNoDeploymentScripts $program
        'PASS 共享管理器完成独立插件更新和按插件身份恢复。'
    }
}
