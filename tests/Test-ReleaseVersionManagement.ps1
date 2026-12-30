#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repository 'tools/release/ReleaseVersions.psm1') -Force
$components = @('desktop','worker','crs.national-team','crs.xueqiu-watch','crs.equity-research')
$root = Join-Path ([IO.Path]::GetTempPath()) ('CRS.VersionTests-'+[guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
function Assert-True($Condition,[string]$Message) { if (!$Condition) { throw $Message } }
function Assert-Rejected([scriptblock]$Action,[string]$Message) {
    $rejected = $false
    try { $null = & $Action } catch { $rejected = $true }
    Assert-True $rejected $Message
}
try {
    $baseline = @{}
    $files = @{}
    foreach ($component in $components) {
        $baseline[$component] = Get-CrsReleaseVersion $component
        $profile = Get-CrsReleaseProfile $component
        $paths = @($profile.Xml)+@(if ($profile.Manifest) { $profile.Manifest })
        $files[$component] = $paths
        foreach ($path in $paths) {
            $target = Join-Path $root $path
            $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
            Copy-Item -LiteralPath (Join-Path $repository $path) -Destination $target
        }
    }
    foreach ($component in $components) {
        $v = [version]$baseline[$component]
        $next = [version]::new($v.Major,$v.Minor,$v.Build+1).ToString()
        $minor = [version]::new($v.Major,$v.Minor+1,0).ToString()
        $major = [version]::new($v.Major+1,0,0).ToString()
        $plan = New-CrsReleaseVersionPlan -Component $component -UsedVersions @($v.ToString()) -RepositoryRoot $root
        Assert-True ($plan.Version -ceq $next -and $plan.Changed) "Patch version incorrect: $component"
        Assert-True ((New-CrsReleaseVersionPlan -Component $component -Bump minor -UsedVersions @($v.ToString()) -RepositoryRoot $root).Version -ceq $minor) 'Minor did not reset patch.'
        Assert-True ((New-CrsReleaseVersionPlan -Component $component -Bump major -UsedVersions @($v.ToString()) -RepositoryRoot $root).Version -ceq $major) 'Major did not reset minor/patch.'
        Assert-True ((New-CrsReleaseVersionPlan -Component $component -Bump custom -CustomVersion $next -UsedVersions @($v.ToString()) -RepositoryRoot $root).Version -ceq $next) 'Custom version incorrect.'
        Assert-Rejected { New-CrsReleaseVersionPlan -Component $component -Bump custom -CustomVersion $v.ToString() -UsedVersions @($v.ToString()) -RepositoryRoot $root } 'Already used version accepted.'
        Assert-Rejected { New-CrsReleaseVersionPlan -Component $component -DraftVersions @($v.ToString()) -RepositoryRoot $root } 'Existing draft was not protected.'
        $before = @{}
        foreach ($other in $components | Where-Object { $_ -ne $component }) {
            foreach ($path in $files[$other]) { $before[$path] = (Get-FileHash -LiteralPath (Join-Path $root $path)).Hash }
        }
        Set-CrsReleaseVersion $component $plan.Version $root
        Assert-True ((Get-CrsReleaseVersion $component $root) -ceq $next) 'Prepared mirrors disagree.'
        foreach ($path in $before.Keys) { Assert-True ((Get-FileHash -LiteralPath (Join-Path $root $path)).Hash -ceq $before[$path]) "Unrelated component changed: $path" }
        $retry = New-CrsReleaseVersionPlan -Component $component -UsedVersions @($v.ToString()) -RepositoryRoot $root
        Assert-True (!$retry.Changed -and $retry.Version -ceq $next) 'Retry incremented a pending version.'
        Assert-True ((Resolve-CrsReleaseVersion $component '' $root) -ceq $next) 'Empty version input was not resolved.'
        Assert-Rejected { Resolve-CrsReleaseVersion $component $v.ToString() $root } 'Stale manual input accepted.'
        Write-Host "PASS version preparation, isolation and retry: $component"
    }
    # Deliberately desynchronize one plugin mirror and fail before building any assets.
    $profile = Get-CrsReleaseProfile 'crs.national-team'
    $manifest = Join-Path $root $profile.Manifest
    $m = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    $m.version = '0.0.1'
    $m | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath $manifest -Encoding utf8
    Assert-Rejected { Get-CrsReleaseVersion 'crs.national-team' $root } 'Mismatched plugin project and manifest versions accepted.'
    Write-Host 'PASS all release version management checks.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $root).Path
    $expected = Join-Path ([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) ([IO.Path]::GetFileName($root))
    if ($resolved -ine $expected -or [IO.Path]::GetFileName($resolved) -notmatch '^CRS\.VersionTests-[a-f0-9]{32}$') { throw 'Unexpected test cleanup path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
