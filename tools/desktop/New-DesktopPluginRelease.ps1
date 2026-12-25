#Requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidateSet('crs.xueqiu-watch','crs.national-team')][string]$PluginId,
    [Parameter(Mandatory)][string]$DesktopDirectory,
    [Parameter(Mandatory)][string]$PluginVersion,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$MinimumWorkerVersion
)

$ErrorActionPreference = 'Stop'
if ($PluginVersion -cnotmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') {
    throw '插件发行版本必须采用 X.Y.Z。'
}

$desktop = (Get-Item -LiteralPath $DesktopDirectory).FullName
$desktopAssembly = Join-Path $desktop 'CRS.Desktop.Wpf.dll'
$desktopVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($desktopAssembly).ProductVersion.Split('+')[0]
if ($desktopVersion -cnotmatch '^\d+\.\d+\.\d+$') { throw '无法读取目标 WPF 的发行版本。' }
$desktopDeps = Get-Content -LiteralPath (Join-Path $desktop 'CRS.Desktop.Wpf.deps.json') -Raw | ConvertFrom-Json -AsHashtable
$windowsSdk = @($desktopDeps.libraries.Keys | Where-Object { $_ -match '^runtimepack\.Microsoft\.Windows\.SDK\.NET\.Ref/\d+(\.\d+)+$' })
if ($windowsSdk.Count -ne 1) { throw '无法确定目标 WPF 的 Windows SDK 运行库。' }
$windowsSdkVersion = $windowsSdk[0].Split('/')[1]
$destination = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $destination) -or
    $destination.StartsWith($desktop.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw '发行输出须为桌面安装之外的全新目录。'
}

$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Import-Module (Join-Path $repository 'tools/background/WorkerMaintenance.psm1') -Force
$profile = Get-WorkerPluginUpdateProfile $PluginId
$project = if ($PluginId -eq 'crs.national-team') {
    Join-Path $repository 'src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch'
} else {
    Join-Path $repository 'src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf'
}
$entryName = Split-Path $project -Leaf
$hotSwap = $false
$capability = Join-Path $desktop 'desktop-plugin-hot-swap.json'
if (Test-Path -LiteralPath $capability -PathType Leaf) {
    $hotSwap = (Get-Content -LiteralPath $capability -Raw | ConvertFrom-Json).mode -ceq 'side-by-side-v1'
}
$entryAssembly = "$entryName.dll"
$tempRoot = [IO.Directory]::CreateTempSubdirectory('crs-desktop-plugin-').FullName
$stage = Join-Path $tempRoot 'publish'
$build = Join-Path $tempRoot 'build'
try {
    dotnet publish $project -c Release --no-restore -m:1 -o $stage -p:DisableTransitiveProjectReferences=true "-p:DesktopPluginVersion=$PluginVersion" "-p:DesktopPluginHotSwap=$($hotSwap.ToString().ToLowerInvariant())" "-p:DesktopPluginHostDirectory=$desktop" "-p:PluginReleaseCommonDirectory=$desktop" "-p:DesktopPluginOutput=$build" "-p:WindowsSdkPackageVersion=$windowsSdkVersion"
    if ($LASTEXITCODE -ne 0) { throw '桌面插件构建失败。' }

    $entry = Join-Path $stage $entryAssembly
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($entry).ProductVersion.Split('+')[0] -cne $PluginVersion) {
        throw '构建版本与插件发行版本不一致。'
    }
    $pluginManifest = Join-Path $stage 'plugin.json'
    $manifest = Get-Content -LiteralPath $pluginManifest -Raw | ConvertFrom-Json -AsHashtable
    $manifest.version = $PluginVersion
    $manifest.minHostVersion = $desktopVersion
    $manifest.maxHostVersion = $desktopVersion
    $manifest.workerProtocol = 2
if ($hotSwap) {
    # Assembly identity remains stable; PluginGenerationLoadContext isolates each release generation.
    $manifest.hotSwapMode = 'side-by-side-v1'
    $manifest.entryAssembly = $entryAssembly
    $manifest.files = @($entryAssembly, [IO.Path]::ChangeExtension($entryAssembly, '.deps.json'))
}
    foreach ($key in 'backgroundEntry','hostContract','storageMigrationEntry') { $null = $manifest.Remove($key) }
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $pluginManifest -Encoding utf8

    Assert-WorkerNoDeploymentScripts $stage
    Import-Module (Join-Path $repository 'tools/release/WindowsPayload.psm1') -Force
    $symbols=if($env:CRS_SYMBOLS_ROOT){$env:CRS_SYMBOLS_ROOT}else{"$OutputDirectory.symbols"}
    Select-CrsWindowsPayload $stage "$PluginId-desktop" $symbols
    $shared = [ordered]@{}
    $files = @(
        Get-ChildItem -LiteralPath $stage -Recurse -File | Where-Object {
            $relative = [IO.Path]::GetRelativePath($stage, $_.FullName).Replace('\', '/')
            if ($_.Name -match '\.(?:pfx|p12|key|db|sqlite3?|bak|log|crsvault|crsbak|Jobs\.dll)$' -or
                $_.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "插件包包含不允许的文件：$relative" }
            if ($relative -notmatch '/' -and $_.Extension -eq '.dll') {
                $hostFile = Join-Path $desktop $_.Name
                if (Test-Path -LiteralPath $hostFile -PathType Leaf) {
                    $expected = (Get-FileHash -LiteralPath $hostFile -Algorithm SHA256).Hash
                    if ((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash -cne $expected) {
                        throw "插件与目标 WPF 共享组件不匹配：$relative"
                    }
                    $shared[$relative] = $expected
                    return $false
                }
            }
            return $true
        }
    )
    foreach ($name in 'CRS.Plugin.Wpf.dll', 'CRS.Plugin.Abstractions.dll', 'CRS.Worker.Ipc.dll') {
        $shared[$name] = (Get-FileHash -LiteralPath (Join-Path $desktop $name) -Algorithm SHA256).Hash
    }
    if (($files | Measure-Object Length -Sum).Sum -gt 200MB) { throw '插件解压大小超出客户端限制。' }

    $null = New-Item -ItemType Directory -Path $destination
    $archiveName = "CRS.$($profile.Name).Desktop-$PluginVersion-wpf-$desktopVersion-win-x64.zip"
    $archive = Join-Path $destination $archiveName
    $index = Join-Path $stage 'desktop-host.json'
    $shared | ConvertTo-Json | Set-Content -LiteralPath $index -Encoding utf8
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $files) {
            $name = [IO.Path]::GetRelativePath($stage, $file.FullName).Replace('\', '/')
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $name)
        }
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $index, 'desktop-host.json')
    } finally { $zip.Dispose() }
    Assert-CrsWindowsArchive $archive
    if ((Get-Item -LiteralPath $archive).Length -gt 64MB) { throw '插件 ZIP 超出客户端限制。' }
    $digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $destination 'SHA256SUMS.txt'), "$digest  $archiveName`n", [Text.Encoding]::ASCII)
    if (!$MinimumWorkerVersion) {
        $MinimumWorkerVersion = ([xml](Get-Content -LiteralPath (Join-Path $repository 'src/Worker/WorkerVersion.props') -Raw)).Project.PropertyGroup.Version
    }
    if ($MinimumWorkerVersion -cnotmatch '^\d+\.\d+\.\d+$') { throw '无法确定兼容的最低 Worker 版本。' }
    @{minimumWorkerVersion=$MinimumWorkerVersion;packageBytes=(Get-Item -LiteralPath $archive).Length} | ConvertTo-Json -Compress |
        Set-Content -LiteralPath "$archive.json" -Encoding utf8
    Write-Output "GitHub Release tag: $($profile.Tag)$PluginVersion"
    Write-Output $archive
} finally {
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if ([IO.Path]::GetFullPath($tempRoot).StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
