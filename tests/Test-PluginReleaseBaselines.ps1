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
$index = @(@{id='crs.national-team'; version='2.0.9'}, @{id='crs.xueqiu-watch'; version='1.0.7'})
$companion = Find-CrsCompanionWorkerDeltas $catalog 'crs.xueqiu-watch' '2.0.11' $hash $index
Assert-True ($companion.Version -eq '2.1.0' -and $companion.PluginId -eq 'crs.national-team') 'Wrong fingerprint selected for companion.'
$reverse = Find-CrsCompanionWorkerDeltas $catalog 'crs.national-team' '2.0.11' $hash $index
Assert-True ($reverse.Version -eq '1.0.8' -and $reverse.PluginId -eq 'crs.xueqiu-watch') 'Reverse companion was not discovered.'
Assert-True ($null -eq (Find-CrsCompanionWorkerDeltas $catalog 'crs.xueqiu-watch' '2.0.10' $hash $index)) 'Mismatched host must be ignored.'
$index += @{id='crs.equity-research'; version='1.0.0'}
$catalog += New-Release 'plugin-equity-research-v1.0.1' @((New-Asset 'CRS.EquityResearch.Worker-1.0.1-worker-2.0.11-aaaaaaaaaaaa-win-x64.zip'))
$peers = @(Find-CrsCompanionWorkerDeltas $catalog 'crs.equity-research' '2.0.11' $hash $index)
Assert-True (($peers.PluginId | Sort-Object) -join ',' -ceq 'crs.national-team,crs.xueqiu-watch') 'Expected both other channels.'
$index[0].version = '2.1.0'
$only = @(Find-CrsCompanionWorkerDeltas $catalog 'crs.xueqiu-watch' '2.0.11' $hash $index)
Assert-True ($only.Count -eq 1 -and $only[0].PluginId -ceq 'crs.equity-research') 'Equal or stale companion must be ignored.'
Assert-Rejected { Resolve-CrsPluginHostBaselines @($d10) } 'Missing Worker must fail before build.'
Assert-Rejected { Resolve-CrsPluginHostBaselines @($d10,$w10,(New-Release 'worker-v2.0.12' @())) } 'Missing latest asset must not silently downgrade.'
Assert-Rejected { Resolve-CrsPluginHostBaselines @($d10,(New-Release 'worker-v2.0.12' @((New-Asset 'CRS.Worker.Service-win-x64-unsigned.zip' 'invalid')))) } 'Missing SHA-256 must fail closed.'
Assert-CrsPinnedAsset $d10 $d10.tag_name $hosts.DesktopAsset $hosts.DesktopDigest
Assert-CrsPinnedAsset $w11 $w11.tag_name $hosts.WorkerAsset $hosts.WorkerDigest
Assert-CrsPinnedAsset $nt $companion.Tag $companion.Asset $companion.Digest
foreach ($changed in @(
    (New-Release $d10.tag_name @((New-Asset $hosts.DesktopAsset ('sha256:' + 'b' * 64)))),
    (New-Release $d10.tag_name @($d10.assets[0],$d10.assets[0])),
    (New-Release $d10.tag_name @()),
    (New-Release $d10.tag_name $d10.assets $true),
    (New-Release 'desktop-v1.0.11' $d10.assets)
)) {
    Assert-Rejected { Assert-CrsPinnedAsset $changed $d10.tag_name $hosts.DesktopAsset $hosts.DesktopDigest } 'Changed baseline must be rejected.'
}
$state.Fail = $true
Assert-Rejected { Get-CrsPublishedReleaseCatalog 'example/test' -InvokeApi $invokeApi } 'API failure must block release.'
Write-Host 'PASS automatic plugin release host discovery, fingerprint matching and fail-closed validation.'

# Exercise the actual workflow download function with an isolated CLI and temporary files.
& {
    $workflow = Get-Content "$PSScriptRoot/../.github/workflows/plugin-release.yml" -Raw
    $body = [regex]::Match($workflow, '(?ms)^          function Get-VerifiedReleaseAsset\(.*?^          \}').Value
    if (!$body) { throw 'Missing workflow baseline verification.' }
    . ([scriptblock]::Create($body))
    $root = [IO.Directory]::CreateTempSubdirectory().FullName

    $previous = $env:GITHUB_STEP_SUMMARY
    $env:GITHUB_STEP_SUMMARY = Join-Path $root 'summary.md'
    $name = 'host.zip'
    $path = Join-Path $root $name
    $bytes = [byte[]](1,2,3)
    $pin = 'sha256:' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    $publication = New-Release 'desktop-v1.0.10' @((New-Asset $name $pin))
    function gh {
        $global:LASTEXITCODE = 0
        if ($args[0] -eq 'api') { return ($publication | ConvertTo-Json -Depth 6 -Compress) }
        if ($args[0] -ne 'release' -or $args[1] -ne 'download') { throw 'Unexpected CLI invocation.' }
        [IO.File]::WriteAllBytes($args[-1], $bytes)
    }
    try {
        $actual = Get-VerifiedReleaseAsset $publication.tag_name $name $pin
        Assert-True ($actual -eq $path) 'Pinned download failed.'
        $bytes = [byte[]](3,2,1)
        Assert-Rejected { Get-VerifiedReleaseAsset $publication.tag_name $name $pin } 'Corrupt download accepted.'
        $publication.assets[0].digest = 'sha256:' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        Assert-Rejected { Get-VerifiedReleaseAsset $publication.tag_name $name $pin } 'Replacement accepted.'
    } finally {
        Remove-Item -LiteralPath $path, $env:GITHUB_STEP_SUMMARY -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $root
        $env:GITHUB_STEP_SUMMARY = $previous
    }
}
Write-Host 'PASS workflow download rejects changed bytes and same-tag replacements.'

# Run only the final comparison, never the publish command.
& {
    $workflow = Get-Content "$PSScriptRoot/../.github/workflows/plugin-release.yml" -Raw
    $gate = [regex]::Match($workflow, '(?ms)^          if \(\$current.Desktop -cne .*?^          \}').Value
    if (!$gate) { throw 'Missing pre-publication baseline check.' }
    $compare = [scriptblock]::Create($gate)
    $current = $hosts.PSObject.Copy()
    $saved = @{}
    try {
        foreach ($field in $hosts.PSObject.Properties.Name) {
            $key = $field.ToUpperInvariant()
            if ($key -in 'DESKTOP','WORKER') { $key += '_VERSION' }
            $saved[$key] = [Environment]::GetEnvironmentVariable($key)
            [Environment]::SetEnvironmentVariable($key, $hosts.$field)
        }
        & $compare
        foreach ($field in $hosts.PSObject.Properties.Name) {
            $current.$field = 'changed'
            Assert-Rejected $compare "Changed $field must block publication."
            $current.$field = $hosts.$field
        }
    } finally {
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    }
}
Write-Host 'PASS pre-publication comparison of both host versions, assets and digests.'
$module = Get-Module PluginReleaseBaselines
foreach ($code in 1,128) {
    $blocked = $false
    try {
        & $module {
            param($exitCode)
            function git { $global:LASTEXITCODE = $exitCode }
            Assert-CrsRoutedReadHost 'refs/tags/synthetic'
        } $code
    } catch {
        $blocked = if ($code -eq 1) { $_.Exception.Message.Contains('Incompatible baseline') }
                   else { $_.Exception.Message.Contains('Cannot inspect Worker source') }
    }
    Assert-True $blocked "Worker source check must fail closed for git exit $code."
}
Assert-CrsRoutedReadHost HEAD
Write-Host 'PASS Xueqiu routed read preflight and unavailable tag rejection.'
