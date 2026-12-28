#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$check = Join-Path $PSScriptRoot '../tools/desktop/Test-DesktopPackage.ps1'
$temp = [IO.Directory]::CreateTempSubdirectory('crs-host-audit-')
try {
    $root = Join-Path $temp.FullName 'host'
    $null = [IO.Directory]::CreateDirectory((Join-Path $root 'Plugins'))
    foreach ($name in 'CRS.Desktop.Wpf.exe','CRS.Desktop.Wpf.dll','CRS.Desktop.Wpf.deps.json',
            'CRS.Desktop.Wpf.runtimeconfig.json','CRS.AI.Transport.dll') {
        [IO.File]::WriteAllText((Join-Path $root $name), 'fixture')
    }
    $index = Join-Path $root 'Plugins/trusted-plugins.json'
    foreach ($extra in '', 'index', 'Plugins/unknown.dll', 'CRS.Plugins.Demo.dll', 'plugin.json', 'WebView2Loader.dll', 'extra.zip') {
        [IO.File]::WriteAllText($index, $(if ($extra -eq 'index') { '[{}]' } else { '[]' }))
        if ($extra -and $extra -ne 'index') { [IO.File]::WriteAllText((Join-Path $root $extra), 'plugin') }
        $zip = Join-Path $temp.FullName 'host.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($root, $zip)
        foreach ($arguments in @{ DesktopDirectory=$root }, @{ ArchivePath=$zip }) {
            try {
                & $check @arguments
                if ($extra) { throw "错误接受额外载荷 $extra" }
            } catch {
                if (!$extra -or $_.Exception.Message -notmatch '^Desktop host (requires|contains)') { throw }
            }
        }
        Remove-Item -LiteralPath $zip
        if ($extra -and $extra -ne 'index') { Remove-Item -LiteralPath (Join-Path $root $extra) }
    }
    Write-Output 'PASS 纯宿主目录及 ZIP 拒绝非空索引、业务文件、演示插件、专用依赖和嵌套 ZIP。'
} finally {
    $temp.Delete($true)
}
