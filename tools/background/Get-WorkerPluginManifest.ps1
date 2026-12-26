param([Parameter(Mandatory)][string]$Path, [string]$Version)
$ErrorActionPreference = 'Stop'
# 整包与独立更新共用同一后台投影。保留存储迁移入口，不把桌面导航权限和文件清单带入服务。
$manifest = Get-Content -LiteralPath $Path -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
if (!$manifest.backgroundEntry.assembly -or !$manifest.backgroundEntry.type -or !$manifest.hostContract) {
    throw "缺少后台插件入口或宿主契约：$Path"
}
if ($Version) { $manifest.version = $Version }
foreach ($key in 'entryAssembly','entryType','contractApi','minHostVersion','requestedCapabilities','files') {
    $null = $manifest.Remove($key)
}
return $manifest
