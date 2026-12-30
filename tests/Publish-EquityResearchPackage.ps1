param([Parameter(Mandatory)][string]$OutputDirectory,[ValidateSet('Debug','Release')][string]$Configuration='Release',[switch]$BackgroundOnly)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw '价值红利选股包需要新的输出目录。' }
$projectRoot = Join-Path $repo 'src/Plugins/EquityResearch'
$projects = @('CRS.Plugins.EquityResearch.Jobs')
# 后台入口经 Worker 数据网关同步同花顺数据并运行筛选；桌面入口展示清单和证据卡。
if (!$BackgroundOnly) { $projects += 'CRS.Plugins.EquityResearch.Wpf' }
foreach ($project in $projects) {
    & dotnet publish (Join-Path $projectRoot "$project/$project.csproj") -c $Configuration --no-self-contained --no-restore -m:1 -o $output
    if ($LASTEXITCODE -ne 0) { throw "价值红利选股入口发布失败：$project" }
}
if ($BackgroundOnly) {
    & (Join-Path $repo 'tools/background/Get-WorkerPluginManifest.ps1') -Path (Join-Path $projectRoot 'plugin.json') |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'plugin.json') -Encoding utf8
}
