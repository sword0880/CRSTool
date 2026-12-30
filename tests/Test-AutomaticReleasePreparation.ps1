#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repository 'tools/release/ReleaseVersions.psm1') -Force
$root = Join-Path ([IO.Path]::GetTempPath()) ('CRS.AutoRelease-'+[guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
$state = @{ Releases='[[]]'; Refs='[]'; Pushes=0; ApiFailure=$false; Stale=$false; Head=('a'*40); Tags=@(); Changed=@(); Hosts=@(); BundledVersion='' }
function gh {
    if ($args[0] -ne 'api') { throw 'Unexpected GitHub mutation.' }
    $global:LASTEXITCODE = if ($state.ApiFailure) { 1 } else { 0 }
    if ($args[-1] -like '*/releases?*') { return $state.Releases }
    if ($args[-1] -like '*/git/matching-refs/tags/*') { return $state.Refs }
    throw 'Unexpected API request.'
}
function git {
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'rev-parse' { return $state.Head }
        'ls-remote' { if ($state.Stale) { return ('b'*40)+"`trefs/heads/main" }; return $state.Head+"`trefs/heads/main" }
        'status' { return }
        'tag' { if ($args[2] -eq 'desktop-v*' -and $args.Count -eq 4) { return $state.Hosts }; return $state.Tags }
        'show' { return '{"version":"'+$state.BundledVersion+'"}' }
        'diff' { return $state.Changed }
        '-c' { $state.Head = 'c'*40; return }
        'push' { if ($args -contains '--force' -or $args[-1] -ne 'HEAD:refs/heads/main') { throw 'Unsafe version push.' }; $state.Pushes++; return }
        default { throw "Unexpected git command: $args" }
    }
}
function Assert-True($Condition,[string]$Message) { if (!$Condition) { throw $Message } }
function Assert-Rejected([scriptblock]$Action,[string]$Message) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert-True $rejected $Message
}
$oldOutput = $env:GITHUB_OUTPUT
$oldSummary = $env:GITHUB_STEP_SUMMARY
try {
    $env:GITHUB_STEP_SUMMARY = ''
    $env:GITHUB_OUTPUT = Join-Path $root 'output'
    $tools = Join-Path $root 'tools/release'
    $null = New-Item -ItemType Directory -Path $tools
    Copy-Item -LiteralPath (Join-Path $repository 'tools/release/ReleaseVersions.psm1'), (Join-Path $repository 'tools/release/Test-ReleaseAvailability.ps1'), (Join-Path $repository 'tools/release/Prepare-PublishVersion.ps1') -Destination $tools
    $script = Join-Path $tools 'Prepare-PublishVersion.ps1'
    foreach ($component in @('desktop','worker','crs.national-team','crs.xueqiu-watch','crs.equity-research')) {
        Import-Module (Join-Path $repository 'tools/release/ReleaseVersions.psm1') -Force
        $profile = Get-CrsReleaseProfile $component
        $current = Get-CrsReleaseVersion $component
        $paths = @($profile.Xml)+@(if ($profile.Manifest) { $profile.Manifest })
        foreach ($path in $paths) {
            $target = Join-Path $root $path
            $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
            Copy-Item -LiteralPath (Join-Path $repository $path) -Destination $target
        }
        $v = [version]$current
        $next = [version]::new($v.Major,$v.Minor,$v.Build+1).ToString()
        $tag = $profile.Tag+$current
        $state.Tags = @($tag)
        $state.Changed = $paths
        $state.Releases = '[[{"tag_name":"'+$tag+'","draft":true}]]'
        $state.Pushes = 0
        $params = @{Component=$component;Mode='publish';Repository='example/test'}
        Assert-Rejected { & $script @params } 'Draft should stop preparation.'
        Assert-True ($state.Pushes -eq 0) 'Draft caused source commit.'
        $state.Releases = '[[]]'
        $state.Refs = '[{"ref":"refs/tags/'+$tag+'"}]'
        Assert-Rejected { & $script @params } 'Orphan tag should stop preparation.'
        $state.Refs = '[]'
        $state.Releases = '[[{"tag_name":"'+$tag+'","draft":false}]]'
        $state.Stale = $true
        Assert-Rejected { & $script @params } 'Stale main was accepted.'
        $state.Stale = $false
        $state.ApiFailure = $true
        Assert-Rejected { & $script @params } 'API failure was accepted.'
        $state.ApiFailure = $false
        Assert-Rejected { & $script @params -RequestedVersion $current } 'Consumed explicit version accepted.'
        $state.Head = 'a'*40
        & $script @params
        Assert-True ($state.Pushes -eq 1) 'Automatic rolling did not push exactly once.'
        Assert-True ((Get-CrsReleaseVersion $component $root) -eq $next) 'Prepared source version differs.'
        Assert-True ((Get-Content $env:GITHUB_OUTPUT) -contains "version=$next") 'Missing version output.'
        Assert-True ((Get-Content $env:GITHUB_OUTPUT) -contains ('commit='+('c'*40))) 'Missing prepared commit output.'
        & $script @params
        Assert-True ($state.Pushes -eq 1) 'Retry incremented an unused version.'
        if ($profile.Manifest) {
            # A version shipped with a host is consumed even without an independent release.
            $state.Tags = @()
            $state.Releases = '[[]]'
            $state.Hosts = @('desktop-v1.2.3')
            $state.BundledVersion = $next
            $nextVersion = [version]$next
            $expected = [version]::new($nextVersion.Major,$nextVersion.Minor,$nextVersion.Build+1).ToString()
            & $script @params
            Assert-True ((Get-CrsReleaseVersion $component $root) -eq $expected) 'Bundled plugin version was reused.'
            Assert-True ($state.Pushes -eq 2) 'Bundled plugin did not roll once.'
            $state.Hosts = @()
        }
        Write-Host "PASS automatic release preparation: $component"
    }
} finally {
    $env:GITHUB_OUTPUT = $oldOutput
    $env:GITHUB_STEP_SUMMARY = $oldSummary
    $resolved = (Resolve-Path -LiteralPath $root).Path
    $expected = Join-Path ([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) ([IO.Path]::GetFileName($root))
    if ($resolved -ine $expected -or [IO.Path]::GetFileName($resolved) -notmatch '^CRS\.AutoRelease-[a-f0-9]{32}$') { throw 'Unexpected test cleanup path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
