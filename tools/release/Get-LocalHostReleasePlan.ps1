#Requires -Version 7.4
# 只读比较本机安装序号与 GitHub 占用情况。不会写版本、创建标签或派发工作流。
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string]$Repository = 'sword0880/CRSTool',
    [string]$DesktopVersion,
    [string]$WorkerVersion
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ReleaseVersions.psm1') -Force

if (!$DesktopVersion) {
    $receipt = Get-Content -Raw -LiteralPath "$env:ProgramFiles/CRS/Desktop/maintenance/desktop-installation.json" | ConvertFrom-Json
    if ($receipt.Stage -ne 'Committed' -or !$receipt.CandidateVersion) { throw '桌面未完成安装，不能推算发行序号。' }
    $DesktopVersion = $receipt.CandidateVersion
}
if (!$WorkerVersion) {
    $health = & "$env:ProgramFiles/CRS/Background/CRS.Worker.Service.exe" --health-probe | ConvertFrom-Json
    if ($LASTEXITCODE -or $health.Health.State -ne 'Running' -or !$health.Health.WorkerVersion) {
        throw '本机 Worker 健康探测未成功，无法确认在用版本。'
    }
    $WorkerVersion = $health.Health.WorkerVersion
}
$installed = @{desktop=$DesktopVersion;worker=$WorkerVersion}
function Read-GitHubPages([string]$Path) {
    $response = gh api --paginate --slurp "repos/$Repository/${Path}?per_page=100"
    if ($LASTEXITCODE) { throw "GitHub 查询失败 $Path" }
    $pages = ConvertFrom-Json -InputObject ($response -join "`n") -NoEnumerate -AsHashtable
    if ($pages -isnot [array] -or !$pages.Count) { throw "无法识别 GitHub 响应 $Path" }
    foreach ($page in $pages) {
        if ($page -isnot [array]) { throw "无法识别 GitHub 分页 $Path" }
        foreach ($item in $page) {
            if ($item -isnot [Collections.IDictionary]) { throw "无法识别 GitHub 条目 $Path" }
            $item
        }
    }
}
$releases = @(Read-GitHubPages 'releases')
$tags = @(foreach ($tag in Read-GitHubPages 'tags') {
    if ($tag.name -isnot [string]) { throw '标签缺少名称。' }
    $tag.name
})
$plans = foreach ($component in 'desktop','worker') {
    $prefix = (Get-CrsReleaseProfile $component).Tag
    $pattern = '^' + [regex]::Escape($prefix) + '((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))$'
    $current = Get-CrsReleaseVersion $component
    $used = @(foreach ($tag in $tags) { if ($tag -cmatch $pattern) { $Matches[1] } })
    $published = @()
    $stable = @()
    $drafts = @()
    foreach ($release in $releases) {
        if ($release.tag_name -isnot [string] -or $release.draft -isnot [bool] -or $release.prerelease -isnot [bool]) {
            throw '发行记录缺少版本或状态。'
        }
        if ($release.tag_name -cnotmatch $pattern) { continue }
        $version = $Matches[1]
        if ($release.draft) { $drafts += $version; continue }
        $published += $version
        if (!$release.prerelease) { $stable += [version]$version }
    }
    if ($used -contains $current -and $published -notcontains $current) { throw "$prefix$current 仅有标签或草稿，请先核对。" }
    $used += $published
    $auto = New-CrsReleaseVersionPlan -Component $component -UsedVersions $used -DraftVersions $drafts
    # 将本机序号也视作已占用。复用正式流水线的语义版本比较、上限与草稿保护。
    $safe = New-CrsReleaseVersionPlan -Component $component -UsedVersions ($used + $installed[$component]) -DraftVersions $drafts
    [pscustomobject]@{
        Component = $component
        Published = ($stable | Sort-Object -Descending | Select-Object -First 1)
        Source = $current
        Installed = $installed[$component]
        Automatic = $auto.Version
        Suggested = $safe.Version
        NeedsCustom = $safe.Version -ne $auto.Version
    }
}
$plans
