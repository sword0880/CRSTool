#Requires -Version 7.4
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Verifies a CRS Worker release against an independently obtained SHA-256 and deploys it on Windows x64.
.EXAMPLE
    .\Deploy-WorkerWindows.ps1 -Version 2.0.2 -ArchiveSha256 $trustedHash -VerifyOnly
.EXAMPLE
    .\Deploy-WorkerWindows.ps1 -Version 2.0.2 -ArchiveSha256 $trustedHash -ArchivePath C:\Deploy\CRS.Worker.Service-win-x64-unsigned.zip
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [string]$ArchivePath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ArchiveSha256,
    [switch]$VerifyOnly,
    [ValidateRange(300,1800)][int]$StartupTimeoutSeconds = 420
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Run this script with Windows x64 PowerShell 7.'
}
Import-Module (Join-Path $PSScriptRoot 'WorkerMaintenance.psm1') -Force
. (Join-Path $PSScriptRoot 'WorkerReleaseArchive.ps1')

$assetName = 'CRS.Worker.Service-win-x64-unsigned.zip'
$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$program = Get-WorkerChild $programFiles 'CRS/Background'
$serviceName = 'CRSBackgroundService'
$stage = Get-WorkerChild $programFiles ('CRS-WorkerDeploy-' + [Guid]::NewGuid().ToString('N'))
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
$acl.SetAccessRuleProtection($true, $false)
foreach ($sidText in @('S-1-5-18','S-1-5-32-544')) {
    $sid = [Security.Principal.SecurityIdentifier]::new($sidText)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl',
        'ContainerInherit,ObjectInherit', 'None', 'Allow'))
}
$null = [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($stage), $acl)

try {
    if ($ArchivePath) {
        $archive = (Get-Item -LiteralPath $ArchivePath).FullName
        Assert-WorkerNoLinks $archive
    } else {
        $releaseUrl = "https://github.com/sword0880/CRSTool/releases/download/worker-v$Version"
        $archive = Get-WorkerChild $stage $assetName
        Invoke-WebRequest -ConnectionTimeoutSeconds 30 -OperationTimeoutSeconds 120 -Uri "$releaseUrl/$assetName" -OutFile $archive
    }

    $candidate = Get-WorkerChild $stage 'package'
    Expand-VerifiedArchive $archive $candidate $ArchiveSha256
    $manifestHash = (Get-FileHash -LiteralPath (Get-WorkerChild $candidate 'release.json')).Hash
    $manifest = Test-WorkerPackage $candidate -ExpectedManifestSha256 $manifestHash
    if ($manifest.version -cne $Version -or -not $manifest.ContainsKey('development') -or
        $manifest.development -isnot [bool] -or $manifest.development) {
        throw 'The manifest must describe the requested production release.'
    }
    $result = [ordered]@{ Action = 'Verified'; Version = $Version; ArchiveSha256 = $ArchiveSha256.ToUpperInvariant();
        ReleaseManifestSha256 = $manifestHash }
    if ($VerifyOnly) { [pscustomobject]$result; return }

    $dotnet = Get-WorkerChild $programFiles 'dotnet/dotnet.exe'
    if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw 'Install the system-wide .NET 10 x64 runtime.' }
    $runtimes = & $dotnet --list-runtimes
    if ($LASTEXITCODE -ne 0 -or -not ($runtimes -match '^Microsoft\.NETCore\.App 10\.')) {
        throw 'Install the system-wide .NET 10 x64 runtime.'
    }

    $mutex = [Threading.Mutex]::new($false, 'Global\CRS.WorkerWindowsDeployment')
    try {
        try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
        if (-not $locked) { throw 'Another Windows Worker deployment is in progress.' }
        try {
            $data = Get-WorkerChild ([Environment]::GetFolderPath('CommonApplicationData')) 'CRS/Background'
            $maintenance = Read-WorkerUpgrade $data
            if ($maintenance -and $maintenance.Stage -notin @('Committed','RolledBack')) {
                throw 'An unfinished upgrade requires Recover-Service.ps1 -Action Status before deployment.'
            }
            $existing = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
            $installedManifest = Get-WorkerChild $program 'release.json'
            if ($existing -and (Test-Path -LiteralPath $installedManifest -PathType Leaf) -and
                (Get-FileHash -LiteralPath $installedManifest).Hash -eq $manifestHash) {
                $result.Action = 'AlreadyInstalled'
            } else {
                $entry = if ($existing) { 'Upgrade-Service.ps1' } else { 'Install-Service.ps1' }
                $deploy = @{ PackageDirectory = $candidate; ExpectedManifestSha256 = $manifestHash }
                if ($existing) {
                    $deploy.StartupTimeoutSeconds = $StartupTimeoutSeconds
                }
                & (Get-WorkerChild $PSScriptRoot $entry) @deploy | Out-Host
                $result.Action = if ($existing) { 'Upgraded' } else { 'Installed' }
            }
            Import-Module (Join-Path $PSScriptRoot 'WorkerUpgradeTransaction.psm1') -Force
            Assert-WorkerServiceRegistration $serviceName $program -RequireAutomatic
            $null = Test-WorkerPackage $program -ExpectedManifestSha256 $manifestHash
            if ((Get-Service -Name $serviceName).Status -ne 'Running') { throw "$serviceName is not running." }
            $operations = New-WorkerServiceOperations $serviceName $program
            if (-not (& $operations.Health)) { throw 'Worker application health probe failed.' }
            $result.ServiceStatus = 'Running'
            $result.HealthProbe = 'Passed'
            [pscustomobject]$result
        } finally { $mutex.ReleaseMutex() }
    } finally { $mutex.Dispose() }
} finally {
    try {
        $null = @(Get-WorkerFiles $stage)
        [IO.Directory]::Delete($stage, $true)
    } catch { Write-Warning "Could not remove the private staging directory $stage. $($_.Exception.Message)" }
}
