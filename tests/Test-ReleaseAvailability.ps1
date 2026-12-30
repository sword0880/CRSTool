#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repository 'tools/release/ReleaseVersions.psm1') -Force
$preflight = Join-Path $repository 'tools/release/Test-ReleaseAvailability.ps1'
$state = @{ Calls = 0; ReleaseJson = '[[]]'; RefJson = '[]'; Fail = '' }
function gh {
    $state.Calls++
    if ($args[0] -cne 'api') { throw 'Preflight attempted a mutation or unexpected CLI operation.' }
    $endpoint = $args[-1]
    if ($endpoint -like '*/releases?per_page=100') {
        if ($args -notcontains '--paginate' -or $args -notcontains '--slurp') { throw 'Release search must include every page.' }
        $global:LASTEXITCODE = if ($state.Fail -eq 'release') { 1 } else { 0 }
        return $state.ReleaseJson
    }
    if ($endpoint -like '*/git/matching-refs/tags/*') {
        $global:LASTEXITCODE = if ($state.Fail -eq 'tag') { 1 } else { 0 }
        return $state.RefJson
    }
    throw "Unexpected API endpoint $endpoint"
}
function Assert-Rejected([scriptblock]$Action,[string]$Expected) {
    try { & $Action } catch { if ($_.Exception.Message -like "*$Expected*") { return }; throw }
    throw "Expected preflight rejection: $Expected"
}

$previousSummary = $env:GITHUB_STEP_SUMMARY
$env:GITHUB_STEP_SUMMARY = ''
try {
    foreach ($component in @('desktop','worker','crs.national-team','crs.xueqiu-watch','crs.equity-research')) {
        $version = Get-CrsReleaseVersion $component
        $tag = (Get-CrsReleaseProfile $component).Tag + $version
        $params = @{Component=$component; Repository='example/test'}
        # A release on a later page must be found, including when the first page has an unrelated tag.
        $state.ReleaseJson = '[[{"tag_name":"unrelated-v1.0.0","draft":false}],[{"tag_name":"'+$tag+'","draft":false}]]'
        $state.Calls = 0
        Assert-Rejected { & $preflight @params -Mode publish } 'Already published'
        if ($state.Calls -ne 1) { throw 'Published version should stop before even checking tag refs.' }
        Assert-Rejected { & $preflight @params -Mode draft } 'Already published'
        $state.ReleaseJson = '[[{"tag_name":"'+$tag+'","draft":true}]]'
        Assert-Rejected { & $preflight @params -Mode publish } 'Draft already exists'
        Assert-Rejected { & $preflight @params -Mode draft } 'Draft already exists'
        $state.Calls = 0
        & $preflight @params -Mode candidate
        if ($state.Calls -ne 0) { throw 'Candidate build queried GitHub release availability.' }
        $state.ReleaseJson = '[[]]'
        $state.RefJson = '[{"ref":"refs/tags/'+$tag+'"}]'
        Assert-Rejected { & $preflight @params -Mode publish } 'Git tag already reserved'
        # Prefix matches are not the same version.
        $state.RefJson = '[{"ref":"refs/tags/'+$tag+'0"}]'
        & $preflight @params -Mode publish
        $state.RefJson = '[]'
        & $preflight @params -Mode draft
        $state.Calls = 0
        Assert-Rejected { & $preflight @params -Mode publish -RequestedVersion '0.0.0' } 'does not match'
        if ($state.Calls -ne 0) { throw 'Wrong requested version reached API.' }
        Write-Host "PASS release availability for $component"
    }
    $params = @{ Component='desktop'; Repository='example/test'; Mode='publish' }
    $state.Fail = 'release'
    Assert-Rejected { & $preflight @params } 'Cannot inspect GitHub releases'
    $state.Fail = 'tag'
    Assert-Rejected { & $preflight @params } 'Cannot inspect Git tag'
    $state.Fail = ''
    $state.ReleaseJson = '{}'
    Assert-Rejected { & $preflight @params } 'Unexpected GitHub releases response'
    $state.ReleaseJson = '[[{"tag_name":"desktop-v0.0.0"}]]'
    Assert-Rejected { & $preflight @params } 'Unexpected GitHub release record'
    $state.ReleaseJson = '[[]]'
    $state.RefJson = '{}'
    Assert-Rejected { & $preflight @params } 'Unexpected GitHub tag response'
    Write-Host 'PASS release preflight API failure and malformed-response guards.'
} finally { $env:GITHUB_STEP_SUMMARY = $previousSummary }
