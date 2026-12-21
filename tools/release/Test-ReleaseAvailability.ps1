#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Component,
    [AllowEmptyString()][string]$RequestedVersion = '',
    [Parameter(Mandatory)][ValidateSet('candidate','draft','publish')][string]$Mode,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')][string]$Repository
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ReleaseVersions.psm1') -Force
$version = Resolve-CrsReleaseVersion $Component $RequestedVersion
$profile = Get-CrsReleaseProfile $Component
$tag = $profile.Tag + $version
$releasesUrl = "https://github.com/$Repository/releases"
$prepareUrl = "https://github.com/$Repository/actions/workflows/prepare-release.yml"

function Write-PreflightSummary([string]$Message) {
    Write-Host $Message
    if ($env:GITHUB_STEP_SUMMARY) { $Message >> $env:GITHUB_STEP_SUMMARY }
}

if ($Mode -eq 'candidate') {
    Write-PreflightSummary "Candidate only: $tag does not reserve or publish a release."
    return
}

# List Releases rather than relying on the tag endpoint: a draft may not yet have a Git tag.
# Use a token with contents:write so drafts are visible; this script only issues GET requests.
$response = gh api --paginate --slurp "repos/$Repository/releases?per_page=100"
if ($LASTEXITCODE -ne 0) { throw "Cannot inspect GitHub releases and drafts for $tag; publication blocked. Check the token and GitHub API availability." }
$pages = ConvertFrom-Json -InputObject ($response -join "`n") -NoEnumerate -AsHashtable
if ($pages -isnot [array] -or $pages.Count -eq 0) { throw 'Unexpected GitHub releases response; publication blocked.' }
$matching = @(
    foreach ($page in $pages) {
        if ($page -isnot [array]) { throw 'Unexpected GitHub release page; publication blocked.' }
        foreach ($release in $page) {
            if ($release -isnot [System.Collections.IDictionary] -or $release.tag_name -isnot [string] -or $release.draft -isnot [bool]) {
                throw 'Unexpected GitHub release record; publication blocked.'
            }
            if ($release.tag_name -ceq $tag) { $release }
        }
    }
)
if (@($matching | Where-Object { !$_.draft }).Count -gt 0) {
    $message = "Already published: $tag（版本已发布，停止构建）。请准备新的 $Component 版本：$prepareUrl；现有发行：$releasesUrl/tag/$tag。"
    Write-PreflightSummary $message
    throw $message
}
if (@($matching | Where-Object draft).Count -gt 0) {
    $message = "Draft already exists: $tag（草稿已存在）。请在 $releasesUrl 审核并继续发布原草稿；不要重新构建、覆盖资产或再次滚码。"
    Write-PreflightSummary $message
    throw $message
}

# Protect reserved/orphan tags too. matching-refs is a prefix search, so require an exact ref.
$response = gh api "repos/$Repository/git/matching-refs/tags/$tag"
if ($LASTEXITCODE -ne 0) { throw "Cannot inspect Git tag $tag; publication blocked." }
$refs = ConvertFrom-Json -InputObject ($response -join "`n") -NoEnumerate -AsHashtable
if ($refs -isnot [array]) { throw 'Unexpected GitHub tag response; publication blocked.' }
foreach ($ref in $refs) {
    if ($ref -isnot [System.Collections.IDictionary] -or $ref.ref -isnot [string]) { throw 'Unexpected GitHub tag record; publication blocked.' }
    if ($ref.ref -ceq "refs/tags/$tag") {
        $message = "Git tag already reserved: $tag（标签已占用但未找到 Release）。请核查原标签或准备新版本：$prepareUrl；不要覆盖原标签。"
        Write-PreflightSummary $message
        throw $message
    }
}
Write-PreflightSummary "PASS release preflight: $tag（版本未占用），继续 $Mode。"
