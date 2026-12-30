#Requires -Version 7.4
# 本机开发安装包。官方 GitHub 仍只发布纯宿主，禁止把开发包作为正式发行物。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$Install
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -eq 'true' -or !$IsWindows) { throw '仅用于 Windows 本地开发。' }
if ($Version.Build -lt 0 -or $Version.Revision -ge 0) { throw '本机安装序号必须为 X.Y.Z。' }
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Import-Module "$repo/tools/release/ReleaseVersions.psm1" -Force
Import-Module "$repo/tools/release/WindowsPayload.psm1" -Force
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw '本地候选需要新目录。' }
$desktop = Join-Path $root 'desktop'
$program = Join-Path $env:ProgramFiles 'CRS/Desktop'
$manager = Join-Path $program 'maintenance'
$baseline = Get-CrsReleaseVersion desktop
if ($Install) {
    $before = Get-Content -LiteralPath "$manager/desktop-installation.json" -Raw | ConvertFrom-Json
    if ($before.Stage -ne 'Committed' -or $Version -le [version]$before.CandidateVersion -or (Test-Path -LiteralPath "$program/$Version")) {
        throw '请核对本机安装状态，选择尚未使用的更高本机安装序号。'
    }
}

# 先按正式规则核验纯宿主，再使用其真实 DLL 编译本地插件。
& "$repo/tests/Publish-Plugins.ps1" -HostOnly -LocalBuildVersion $Version -OutputDirectory $desktop
$actual = [Diagnostics.FileVersionInfo]::GetVersionInfo("$desktop/CRS.Desktop.Wpf.dll").ProductVersion.Split('+')[0]
if ($actual -cne "$Version") { throw '桌面实际安装序号不一致。' }
$index = @()
foreach ($id in 'crs.national-team','crs.xueqiu-watch','crs.equity-research') {
    $release = Get-CrsReleaseVersion $id
    $profile = Get-CrsReleaseProfile $id
    $project = Join-Path $repo $profile.Xml[0]
    dotnet restore $project
    if ($LASTEXITCODE) { throw "$id 依赖还原失败。" }
    $out = Join-Path $root $id
    & "$PSScriptRoot/New-DesktopPluginRelease.ps1" -PluginId $id -PluginVersion $release -DesktopDirectory $desktop -OutputDirectory $out
    $zips = @(Get-ChildItem -LiteralPath $out -File -Filter '*.zip')
    if ($zips.Count -ne 1 -or (Get-Content -LiteralPath "$out/SHA256SUMS.txt" -Raw).Trim() -ne
        "$((Get-FileHash -LiteralPath $zips[0].FullName).Hash)  $($zips[0].Name)") { throw "$id 压缩包校验失败。" }
    $relative = "$id/$release"
    $package = Join-Path $desktop "Plugins/$relative"
    [IO.Compression.ZipFile]::ExtractToDirectory($zips[0].FullName,$package)
    $manifest = Get-Content -LiteralPath "$package/plugin.json" -Raw | ConvertFrom-Json
    if ($manifest.id -cne $id -or $manifest.version -cne $release -or $manifest.minHostVersion -cne "$Version" -or
        $manifest.maxHostVersion -cne "$Version" -or $manifest.workerProtocol -ne 2) { throw "$id 插件身份或协议不匹配。" }
    $shared = Get-Content -LiteralPath "$package/desktop-host.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($name in $shared.Keys) {
        if ($name -ne [IO.Path]::GetFileName($name) -or (Get-FileHash -LiteralPath "$desktop/$name").Hash -ne $shared[$name]) {
            throw "$id 与本机宿主共享组件不匹配。"
        }
    }
    $hashes = [ordered]@{}
    foreach ($file in Get-ChildItem -LiteralPath $package -Recurse -File -Force) {
        $name = [IO.Path]::GetRelativePath($package,$file.FullName).Replace('\','/')
        $hashes[$name] = (Get-FileHash -LiteralPath $file.FullName).Hash
    }
    $index += @{Directory=$relative;Sha256=$hashes}
}
ConvertTo-Json -InputObject $index -Depth 8 | Set-Content -LiteralPath "$desktop/Plugins/trusted-plugins.json" -Encoding utf8
Assert-CrsWindowsPayload $desktop 'desktop-local' 200MB
function Test-LocalDesktopPages([string]$Directory,[string]$Label) {
    $image = Join-Path $root "$Label.png"
    $process = Start-Process -FilePath "$Directory/CRS.Desktop.Wpf.exe" -WindowStyle Hidden -Wait -PassThru -ArgumentList @(
        '--smoke-test','--navigation-plugins-only','--image',('"' + $image + '"'))
    if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath "$root/$Label-plugin-management.png")) {
        throw "本机 $Label 插件页面验收失败，退出码 $($process.ExitCode)。"
    }
}
$archive = Join-Path $root "CRS.Desktop.Local-$Version-win-x64.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($desktop,$archive,[IO.Compression.CompressionLevel]::Optimal,$false)
Assert-CrsWindowsArchive $archive
$sha = (Get-FileHash -LiteralPath $archive).Hash
Test-LocalDesktopPages $desktop 'candidate'
[ordered]@{ LocalBuild="$Version"; SourceVersion=$baseline; ArchiveSha256=$sha; Plugins=$index.Directory } |
    ConvertTo-Json | Set-Content -LiteralPath "$root/build-evidence.json" -Encoding utf8
Write-Host "本机开发包 $Version，源码版本 $baseline，SHA-256 $sha"
if ($Install) {
    $current = Get-Content -LiteralPath "$manager/desktop-installation.json" -Raw | ConvertFrom-Json
    if ($current.TransactionId -ne $before.TransactionId -or $current.Stage -ne 'Committed') { throw '构建期间本机安装状态已变化。' }
    & "$manager/CRS.Desktop.Installer.exe" desktop-install $archive --archive-sha256 $sha --version $Version
    if ($LASTEXITCODE) { throw '本机桌面安装失败。' }
    $after = Get-Content -LiteralPath "$manager/desktop-installation.json" -Raw | ConvertFrom-Json
    if ($after.Stage -ne 'Committed' -or $after.CandidateVersion -ne "$Version" -or $after.CandidateManifestSha256 -ne $sha) {
        throw '本机桌面安装回执不匹配。'
    }
    Test-LocalDesktopPages "$program/$Version" 'installed'
    Write-Host "PASS 本机安装 $Version，市场研究和观点追踪页面加载成功。"
}
