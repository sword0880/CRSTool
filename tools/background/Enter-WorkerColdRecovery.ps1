#Requires -Version 7.0
#Requires -RunAsAdministrator
param(
    [ValidateSet('Enter','ResumeWindows')][string]$Action='Enter',
    [string]$TrustedPublisherThumbprint,
    [switch]$AllowDevelopmentPackage,
    [ValidateRange(180,1800)][int]$StartupTimeoutSeconds=300
)
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'WorkerMaintenance.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'WorkerUpgradeTransaction.psm1') -Force
$name='CRSBackgroundService'
$program=[IO.Path]::GetFullPath((Join-Path $env:ProgramFiles 'CRS/Background'))
$data=[IO.Path]::GetFullPath((Join-Path $env:ProgramData 'CRS/Background'))
$work=[IO.Path]::GetFullPath((Join-Path $env:ProgramData 'CRS/BackgroundRecovery'))
Assert-WorkerServiceRegistration $name $program
$release=Test-WorkerPackage -Directory $program -Publisher $TrustedPublisherThumbprint -Development:$AllowDevelopmentPackage
if($release.coldRecoveryProtocol -ne 1){throw '已安装的 Worker 不支持冷备维护协议。'}
$fingerprint=(Get-FileHash -LiteralPath (Get-WorkerChild $program 'release.json')).Hash
$marker=Get-WorkerChild $data 'maintenance/cold-recovery.json'
$service=New-WorkerServiceOperations $name $program

$maintenance=[IO.FileStream]::new((Get-WorkerChild $data 'maintenance.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
    $journal=Read-WorkerUpgrade $data
    if($journal -and $journal.Stage -notin @('Committed','RolledBack')){throw '存在未解决的 Worker 升级事务。'}
    $marked=Test-Path -LiteralPath $marker
    if($marked -and -not (Test-Path -LiteralPath $marker -PathType Leaf)){throw '冷备维护标记不是常规文件。'}
    if($Action -eq 'Enter' -and -not $marked){
        Assert-WorkerNoLinks $work
        if(-not (Test-Path -LiteralPath $work)){
            $null=New-Item -ItemType Directory -Path $work
            Set-Acl -LiteralPath $work -AclObject (Get-Acl -LiteralPath $data)
        }
        Suspend-WorkerAutomaticCleanup $program $name
        $wasRunning=(Get-Service -Name $name).Status -eq 'Running'
        try {
            & $service.Disable
            & $service.Stop
            $lease=[IO.FileStream]::new((Get-WorkerChild $data 'owner.lock'),[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
            try {
                $null=New-Item -ItemType Directory -Path (Get-WorkerChild $data 'maintenance') -Force
                Write-WorkerJson $marker @{Format=1;SourceReleaseSha256=$fingerprint}
            } finally {$lease.Dispose()}
        } catch {
            if($wasRunning -and -not (Test-Path -LiteralPath $marker)){
                & $service.Enable
                if((Get-Service -Name $name).Status -eq 'Stopped'){& $service.Start}
            }
            throw
        }
    } elseif($Action -eq 'ResumeWindows'){
        if(-not $marked){throw '未找到冷备维护标记。'}
        & $service.Disable
        & $service.Stop
        $lease=[IO.FileStream]::new((Get-WorkerChild $data 'owner.lock'),[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        try { Remove-Item -LiteralPath $marker } finally {$lease.Dispose()}
    }
    # 启动前维持维护锁，阻止另一个管理员在配置修改期间抢占。停写状态由标记跨重启保护。
    & $service.Enable
    if((Get-Service -Name $name).Status -ne 'Running'){& $service.Start}
} finally {$maintenance.Dispose()}

$deadline=[DateTimeOffset]::UtcNow.AddSeconds($StartupTimeoutSeconds)
do {
    if($Action -eq 'Enter'){
        $null=& (Get-WorkerChild $program 'CRS.Worker.Service.exe') --probe-cold-recovery $fingerprint 2>$null
        $ready=$LASTEXITCODE -eq 0
    } else {
        $ready=& $service.Health
    }
    if($ready){
        [pscustomobject]@{ Mode=$Action; SourceReleaseSha256=$fingerprint; EncryptedOutputDirectory=$work }
        return
    }
    Start-Sleep -Seconds 1
} while([DateTimeOffset]::UtcNow -lt $deadline)
throw 'Worker 未确认目标模式。保留维护现场和现有导出，请检查服务状态。'
