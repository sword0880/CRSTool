#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$root/tools/release/ReleaseVersions.psm1" -Force
$scriptPath = "$root/tools/release/Get-LocalHostReleasePlan.ps1"
$desktop = Get-CrsReleaseVersion desktop
$worker = Get-CrsReleaseVersion worker
$local = ([version]$worker).Major + 1
$localVersion = "$local.0.9"
$scenario = 'normal'
function gh {
    $global:LASTEXITCODE = 0
    if ($args[0] -ne 'api' -or $args.Count -ne 4) { throw '只允许读取分页接口。' }
    if ($args[-1] -eq 'repos/example/crs/tags?per_page=100') {
        if ($scenario -eq 'error') { $global:LASTEXITCODE = 1; return }
        if ($scenario -eq 'orphan') { return "[[{`"name`":`"worker-v$worker`"}]]" }
        return "[[{`"name`":`"worker-v$local.0.8`"}]]"
    }
    if ($args[-1] -ne 'repos/example/crs/releases?per_page=100') { throw '未知 API。' }
    $draft = if ($scenario -eq 'draft') { ",{`"tag_name`":`"worker-v$local.0.10`",`"draft`":true,`"prerelease`":false}" }
    $used = if ($scenario -ne 'orphan') { ",{`"tag_name`":`"worker-v$worker`",`"draft`":false,`"prerelease`":false}" }
    "[[{`"tag_name`":`"desktop-v$desktop`",`"draft`":false,`"prerelease`":false}],[{`"tag_name`":`"worker-v$local.0.7`",`"draft`":false,`"prerelease`":true}$used$draft]]"
}
function Read-Plan {
    & $scriptPath -Repository example/crs -DesktopVersion $desktop -WorkerVersion $localVersion
}
$plan = @(Read-Plan)
if ($plan.Count -ne 2 -or $plan[0].NeedsCustom -or !$plan[1].NeedsCustom -or
    $plan[1].Installed -ne $localVersion -or $plan[1].Published.ToString() -ne $worker -or
    $plan[1].Automatic -ne "$local.0.9" -or $plan[1].Suggested -ne "$local.0.10") { throw '版本规划结果不符。' }
foreach ($scenario in 'draft','orphan','error') {
    $blocked = $false
    try { $null = Read-Plan } catch { $blocked = $true }
    if (!$blocked) { throw "未拒绝 $scenario" }
}
if ((Get-CrsReleaseVersion worker) -ne $worker -or (Get-CrsReleaseVersion desktop) -ne $desktop) { throw '意外修改了版本。' }
Write-Host 'PASS 本机宿主序号、正式版与预发行、分页、草稿、孤立标签及 GitHub 请求失败。'
