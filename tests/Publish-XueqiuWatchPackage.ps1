param([Parameter(Mandatory)][string]$OutputDirectory,[ValidateSet('Debug','Release')][string]$Configuration='Release',[switch]$BackgroundOnly)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw '雪球观点追踪包需要新的输出目录。' }
$projectRoot = Join-Path $repo 'src/Plugins/XueqiuWatch'
$projects = @('CRS.Plugins.XueqiuWatch.Jobs')
# 桌面入口管理作者和观点，后台入口通过雪球 API 读取动态与原帖。
if (!$BackgroundOnly) { $projects += 'CRS.Plugins.XueqiuWatch.Wpf' }
foreach ($project in $projects) {
    & dotnet publish (Join-Path $projectRoot "$project/$project.csproj") -c $Configuration --no-self-contained --no-restore -m:1 -o $output
    if ($LASTEXITCODE -ne 0) { throw "雪球观点追踪入口发布失败：$project" }
}
if ($BackgroundOnly) {
    & (Join-Path $repo 'tools/background/Get-WorkerPluginManifest.ps1') -Path (Join-Path $projectRoot 'plugin.json') |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'plugin.json') -Encoding utf8
}
