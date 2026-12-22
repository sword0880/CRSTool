#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/release/PluginReleaseBaselines.psm1') -Force

$hash = 'a' * 64
function New-Asset([string]$Name, [string]$Digest="sha256:$hash") { @{ name=$Name; digest=$Digest } }
function New-Release([string]$Tag, [object[]]$Assets, [bool]$Draft=$false, [bool]$Prerelease=$false) {
    @{ tag_name=$Tag; draft=$Draft; prerelease=$Prerelease; assets=$Assets }
}
function Assert-True($Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Assert-Rejected([scriptblock]$Action, [string]$Message) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    Assert-True $rejected $Message
}

$state = @{ Releases=@(); Fail=$false }
$invokeApi = {
    param([string]$Path)
    if ($Path -ne 'repos/example/test/releases?per_page=100') { throw 'Unexpected API action' }
    @{ ExitCode = $(if ($state.Fail) { 1 } else { 0 })
       Response = (ConvertTo-Json -InputObject $state.Releases -Depth 8 -Compress) }
}.GetNewClosure()

$d9 = New-Release 'desktop-v1.0.9' @((New-Asset 'CRS.Desktop.Wpf-1.0.9-win-x64.zip'))
$d10 = New-Release 'desktop-v1.0.10' @((New-Asset 'CRS.Desktop.Wpf-1.0.10-win-x64.zip'))
$w10 = New-Release 'worker-v2.0.10' @((New-Asset 'CRS-Worker-Windows-Deploy.zip'))
$w11 = New-Release 'worker-v2.0.11' @((New-Asset 'CRS.Worker.Service-win-x64-unsigned.zip'))
$nt = New-Release 'plugin-national-team-v2.1.0' @((New-Asset 'CRS.NationalTeam.Worker-2.1.0-worker-2.0.11-aaaaaaaaaaaa-win-x64.zip'))
$ntWrong = New-Release 'plugin-national-team-v2.1.1' @((New-Asset 'CRS.NationalTeam.Worker-2.1.1-worker-2.0.11-bbbbbbbbbbbb-win-x64.zip'))
$xq = New-Release 'plugin-xueqiu-watch-v1.0.8' @((New-Asset 'CRS.XueqiuWatch.Worker-1.0.8-worker-2.0.11-aaaaaaaaaaaa-win-x64.zip'))
$state.Releases = @(@($d9,$w11,$nt,$ntWrong), @($d10,$w10,$xq,
    (New-Release 'desktop-v1.0.99' @() $true), (New-Release 'worker-v2.0.99' @() $false $true)))
$catalog = @(Get-CrsPublishedReleaseCatalog 'example/test' -InvokeApi $invokeApi)
$hosts = Resolve-CrsPluginHostBaselines $catalog
Assert-True ($hosts.Desktop -eq '1.0.10' -and $hosts.Worker -eq '2.0.11') 'Must pick latest semantic stable versions, across all pages.'
Assert-True ($hosts.WorkerAsset -eq 'CRS.Worker.Service-win-x64-unsigned.zip') 'Wrong Worker asset.'
$companion = Find-CrsCompanionWorkerDelta $catalog 'crs.xueqiu-watch' '2.0.11' $hash '2.0.9'
Assert-True ($companion.Version -eq '2.1.0' -and $companion.PluginId -eq 'crs.national-team') 'Wrong fingerprint selected for companion.'
$reverse = Find-CrsCompanionWorkerDelta $catalog 'crs.national-team' '2.0.11' $hash '1.0.7'
Assert-True ($reverse.Version -eq '1.0.8' -and $reverse.PluginId -eq 'crs.xueqiu-watch') 'Reverse companion was not discovered.'
Assert-True ($null -eq (Find-CrsCompanionWorkerDelta $catalog 'crs.xueqiu-watch' '2.0.11' $hash '2.1.0')) 'Equal or stale companion must be ignored.'
Assert-True ($null -eq (Find-CrsCompanionWorkerDelta $catalog 'crs.xueqiu-watch' '2.0.10' $hash '2.0.9')) 'Mismatched host must be ignored.'
Assert-Rejected { Resolve-CrsPluginHostBaselines @($d10) } 'Missing Worker must fail before build.'
Assert-Rejected { Resolve-CrsPluginHostBaselines @($d10,$w10,(New-Release 'worker-v2.0.12' @())) } 'Missing latest asset must not silently downgrade.'
Assert-Rejected { Resolve-CrsPluginHostBaselines @($d10,(New-Release 'worker-v2.0.12' @((New-Asset 'CRS.Worker.Service-win-x64-unsigned.zip' 'invalid')))) } 'Missing SHA-256 must fail closed.'
$state.Fail = $true
Assert-Rejected { Get-CrsPublishedReleaseCatalog 'example/test' -InvokeApi $invokeApi } 'API failure must block release.'
Write-Host 'PASS automatic plugin release host discovery, fingerprint matching and fail-closed validation.'
