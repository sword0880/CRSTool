#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Component,
    [AllowEmptyString()][string]$RequestedVersion = '',
    [Parameter(Mandatory)][ValidateSet('draft','publish')][string]$Mode,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')][string]$Repository
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ReleaseVersions.psm1') -Force
$current = Resolve-CrsReleaseVersion $Component $RequestedVersion
$profile = Get-CrsReleaseProfile $Component
$head = git rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cnotmatch '^[0-9a-f]{40}$') { throw 'Cannot resolve checked-out commit.' }
$main = git ls-remote origin refs/heads/main
if ($LASTEXITCODE -ne 0 -or !$main -or ($main -split '\s+')[0] -cne $head) {
    throw 'Checked-out source is no longer current main. Dispatch a new release workflow (do not rerun an obsolete dispatch).'
}
$dirty = @(git status --porcelain)
if ($LASTEXITCODE -ne 0 -or $dirty.Count) { throw 'Release preparation requires a clean checkout.' }

# The checkout must contain all tags. Releases also include drafts that may have no Git tag.
$stable = '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'
$tags = @(git tag --list "$($profile.Tag)*")
if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect version tags.' }
$used = @($tags | ForEach-Object { $_.Substring($profile.Tag.Length) } | Where-Object { $_ -cmatch $stable })
$published = @()
$drafts = @()
$response = gh api --paginate --slurp "repos/$Repository/releases?per_page=100"
if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect GitHub releases; publication blocked.' }
$pages = ConvertFrom-Json -InputObject ($response -join "`n") -NoEnumerate -AsHashtable
if ($pages -isnot [array] -or !$pages.Count) { throw 'Unexpected GitHub releases response.' }
foreach ($page in $pages) {
    if ($page -isnot [array]) { throw 'Unexpected GitHub release page.' }
    foreach ($release in $page) {
        if ($release -isnot [System.Collections.IDictionary] -or $release.tag_name -isnot [string] -or $release.draft -isnot [bool]) { throw 'Unexpected GitHub release record.' }
        if (!$release.tag_name.StartsWith($profile.Tag,[StringComparison]::Ordinal)) { continue }
        $v = $release.tag_name.Substring($profile.Tag.Length)
        if ($v -cnotmatch $stable) { continue }
        if ($release.draft) { $drafts += $v } else { $published += $v }
    }
}
if ($drafts -contains $current -or ($used -contains $current -and $published -notcontains $current)) {
    # Existing draft or orphan tag: retain the original preflight diagnostic, never overwrite.
    & (Join-Path $PSScriptRoot 'Test-ReleaseAvailability.ps1') -Component $Component -Mode $Mode -Repository $Repository
    throw 'Current version is already reserved; review the original draft or tag.'
}
$used += $published
if ($profile.Manifest) {
    $hosts = @(git tag --list 'desktop-v*' 'worker-v*' | Where-Object { $_ -cmatch '^(desktop|worker)-v[0-9]+\.[0-9]+\.[0-9]+$' })
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect bundled plugin versions.' }
    foreach ($hostTag in $hosts) {
        # 旧 Desktop 标签曾实际发布业务插件。纯宿主的源码清单不代表发布过该插件版本。
        if ($hostTag -like 'desktop-v*') {
            $workflow = git show "${hostTag}:.github/workflows/desktop-release.yml" 2>$null
            if ($LASTEXITCODE -eq 0 -and $workflow -match 'Publish-Plugins\.ps1\s+-HostOnly\b') { continue }
        }
        $manifest = git show "${hostTag}:$($profile.Manifest)" 2>$null
        if ($LASTEXITCODE -ne 0) { continue } # Historical guests may predate this plugin.
        $bundled = ($manifest -join "`n" | ConvertFrom-Json).version
        if ($bundled -cmatch $stable) { $used += $bundled }
    }
}
$plan = New-CrsReleaseVersionPlan -Component $Component -UsedVersions $used -DraftVersions $drafts
if ($RequestedVersion -and $plan.Changed) { throw "Explicit version $RequestedVersion is no longer available. Leave the version blank to roll automatically, or prepare a custom version." }
if ($plan.Changed) {
    Set-CrsReleaseVersion $Component $plan.Version
}
# Check the selected version against current GitHub state before pushing any source changes.
& (Join-Path $PSScriptRoot 'Test-ReleaseAvailability.ps1') -Component $Component -RequestedVersion $plan.Version -Mode $Mode -Repository $Repository
if ($plan.Changed) {
    $changed = @(git diff --name-only)
    if ($LASTEXITCODE -ne 0 -or !$changed.Count -or @($changed | Where-Object { $_ -cnotin $plan.Files }).Count) { throw 'Unexpected release version changes.' }
    git -c user.name='github-actions[bot]' -c user.email='41898282+github-actions[bot]@users.noreply.github.com' commit -m "Prepare $Component $($plan.Version) for release" -- @changed
    if ($LASTEXITCODE -ne 0) { throw 'Could not commit release version.' }
    $head = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -cnotmatch '^[0-9a-f]{40}$') { throw 'Could not resolve prepared commit.' }
    # No force push or bypass: a concurrent source update or branch rule must stop publication.
    git push origin HEAD:refs/heads/main
    if ($LASTEXITCODE -ne 0) { throw 'Could not update main. Resolve branch protection/concurrent changes or use Prepare CRS Release and merge the version PR.' }
}
"Release source: $Component $current -> $($plan.Version) ($head)" | Write-Host
if ($env:GITHUB_STEP_SUMMARY) { "Release source: $Component $current -> $($plan.Version) ($head)" >> $env:GITHUB_STEP_SUMMARY }
if ($env:GITHUB_OUTPUT) {
    "commit=$head" >> $env:GITHUB_OUTPUT
    "version=$($plan.Version)" >> $env:GITHUB_OUTPUT
}
