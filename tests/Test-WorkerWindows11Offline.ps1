#Requires -Version 5.1
#Requires -RunAsAdministrator
param(
    [Parameter(Mandatory)][string]$PayloadDirectory,
    [string]$LogDirectory = 'C:\CRS-Acceptance'
)
$ErrorActionPreference = 'Stop'
$os = Get-CimInstance Win32_OperatingSystem
$machine = Get-CimInstance Win32_ComputerSystem
if ($os.ProductType -ne 1 -or [int]$os.BuildNumber -lt 22000 -or $machine.Model -notmatch 'VirtualBox' -or
    @(Get-NetAdapter -Physical | Where-Object Status -eq Up).Count -gt 0) {
    throw '请在断网的 Windows 11 VirtualBox 来宾中运行。'
}
if ((Get-Command pwsh.exe -ErrorAction SilentlyContinue) -or
    (Test-Path (Join-Path $env:ProgramFiles 'PowerShell\7\pwsh.exe')) -or
    (Test-Path (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.NETCore.App\10.*'))) {
    throw '需要没有 PowerShell 7 和系统 .NET 10 的干净来宾。'
}
$serviceName = 'CRSBackgroundService'
$program = Join-Path $env:ProgramFiles 'CRS\Background'
$data = Join-Path $env:ProgramData 'CRS\Background'
$manager = Join-Path $env:ProgramFiles 'CRS\WorkerInstaller\CRS.Installer.Windows.exe'
if ((Get-Service $serviceName -ErrorAction SilentlyContinue) -or (Test-Path $program) -or (Test-Path $data)) {
    throw '来宾已存在 Worker，需使用干净快照。'
}
$null = New-Item -ItemType Directory -Path $LogDirectory -Force
Start-Transcript -LiteralPath (Join-Path $LogDirectory 'acceptance.log') -Force
try {
    function Invoke-Setup([string]$Version, [int]$ExpectedCode, [string]$Step) {
        $setup = Join-Path $PayloadDirectory "Setup-$Version.exe"
        $log = Join-Path $LogDirectory "$Step.log"
        $process = Start-Process -FilePath $setup -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG=`"$log`"" -Wait -PassThru
        try {
            if ($process.ExitCode -ne $ExpectedCode) {
                Get-Content -LiteralPath $log -Tail 30 | Out-Host
                throw "安装程序退出码 $($process.ExitCode)，预期 $ExpectedCode。"
            }
        } finally { $process.Dispose() }
    }
    function Invoke-Manager([int]$ExpectedCode, [string[]]$Arguments) {
        $process = Start-Process -FilePath $manager -ArgumentList $Arguments -Wait -PassThru -NoNewWindow
        try {
            if ($process.ExitCode -ne $ExpectedCode) {
                throw "安装管理器退出码 $($process.ExitCode)，预期 $ExpectedCode。"
            }
        } finally { $process.Dispose() }
    }
    function Assert-Installed([string]$Version) {
        $path = Join-Path $program 'release.json'
        $release = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
        $service = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
        if ($release.version -ne $Version -or $service.StartName -ne 'NT AUTHORITY\LocalService' -or
            $service.StartMode -ne 'Auto' -or $service.State -ne 'Running') {
            throw '已安装版本、SCM 账户或运行状态不符。'
        }
        $sid = (New-Object Security.Principal.NTAccount('NT SERVICE', $serviceName)).Translate(
            [Security.Principal.SecurityIdentifier])
        foreach ($directory in @($program, $data)) {
            $acl = Get-Acl -LiteralPath $directory
            $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
                Where-Object { $_.IdentityReference -eq $sid })
            if (!$acl.AreAccessRulesProtected -or $rules.Count -ne 1 -or
                [bool]($rules[0].FileSystemRights -band [Security.AccessControl.FileSystemRights]::WriteData) -ne ($directory -eq $data)) {
                throw '服务 SID 的目录权限不符。'
            }
        }
        & (Join-Path $program 'CRS.Worker.Service.exe') --health-probe
        if ($LASTEXITCODE -ne 0) { throw 'Worker 健康探针失败。' }
        Write-Host "PASS Worker $Version SCM、ACL、健康检查"
    }

    Write-Host "$($os.Caption) $($os.BuildNumber) $($os.OSArchitecture)，来宾网卡离线，系统未安装 PowerShell 7 或 .NET 10。"
    Get-ChildItem -LiteralPath $PayloadDirectory -Filter 'Setup-*.exe' | Get-FileHash | Format-Table -AutoSize
    Invoke-Setup '2.0.6' 0 'install'
    Assert-Installed '2.0.6'
    $key = Join-Path $data 'service-key.dpapi'
    $keyHash = (Get-FileHash -LiteralPath $key).Hash
    Invoke-Setup '2.0.6' 0 'repeat'
    if ((Get-FileHash -LiteralPath $key).Hash -ne $keyHash) { throw '重复安装更换了 DPAPI 密钥。' }
    Invoke-Setup '2.0.7' 0 'upgrade'
    Assert-Installed '2.0.7'
    $journal = Get-Content -Raw -LiteralPath (Join-Path $data 'maintenance\upgrade.json') | ConvertFrom-Json
    if ($journal.Stage -ne 'Committed' -or (Get-FileHash -LiteralPath $key).Hash -ne $keyHash) {
        throw '升级事务没有提交或更换了 DPAPI 密钥。'
    }
    Invoke-Setup '2.0.6' 7 'downgrade'
    Assert-Installed '2.0.7'
    Invoke-Manager 0 @('recover', 'ResumeConfirmed')
    $digest = (Get-FileHash -LiteralPath (Join-Path $program 'release.json')).Hash
    Invoke-Manager 0 @('cold-enter', '--manifest-sha256', $digest)
    Invoke-Manager 1 @('uninstall')
    Invoke-Manager 0 @('cold-resume', '--manifest-sha256', $digest)
    Assert-Installed '2.0.7'
    Invoke-Manager 0 @('uninstall')
    if ((Get-Service $serviceName -ErrorAction SilentlyContinue) -or (Test-Path $program) -or
        (Get-FileHash -LiteralPath $key).Hash -ne $keyHash -or
        !(Test-Path (Join-Path $data 'scheduler-config.db'))) {
        throw '卸载状态或保留数据不符。'
    }
    Write-Host 'PASS 离线首装、重复安装、升级、降级拒绝、恢复、冷备、卸载和密钥保留'
} finally { Stop-Transcript }
