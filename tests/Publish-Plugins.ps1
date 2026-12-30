param([string]$OutputDirectory = "$PSScriptRoot/../artifacts/plugin-preview", [switch]$IncludeDemo, [ValidateSet('Debug','Release')][string]$Configuration='Release',
    [switch]$DesktopOnly, [switch]$HostOnly, [ValidatePattern('^\d+\.\d+\.\d+$')][string]$LocalBuildVersion)
if ($HostOnly -and ($IncludeDemo -or $DesktopOnly)) { throw '纯宿主不能和插件集成预览模式混用。' }
# DesktopOnly 是含插件的本地集成预览。正式发行仅使用 HostOnly。
if ($HostOnly) { $DesktopOnly = $true }
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Import-Module (Join-Path $repo 'tools/release/ReleaseVersions.psm1') -Force
$destination = [IO.Path]::GetFullPath($OutputDirectory)
Import-Module (Join-Path $repo 'tools/release/WindowsPayload.psm1') -Force
$symbols=if($env:CRS_SYMBOLS_ROOT){$env:CRS_SYMBOLS_ROOT}else{"$destination.symbols"}
$runtime=@('--no-restore','-p:DebugType=None','-p:DebugSymbols=false')
if ($DesktopOnly) {
    if ((Test-Path -LiteralPath $destination) -and (Get-ChildItem -LiteralPath $destination -Force)) { throw '正式发布需要空目录。' }
    $runtime=@('-r','win-x64','--self-contained','false','--artifacts-path',"$destination.build",'-p:NuGetLockFilePath=obj/desktop-host-win-x64.publish.lock.json')
}
if ($LocalBuildVersion) {
    if (!$HostOnly -or $env:GITHUB_ACTIONS -eq 'true') { throw '本机安装序号仅用于本地开发包的宿主构建。' }
    $runtime += "-p:CrsLocalDesktopVersion=$LocalBuildVersion"
}
New-Item -ItemType Directory -Force -Path $destination | Out-Null
dotnet publish "$repo/src/Desktop/CRS.Desktop.Wpf/CRS.Desktop.Wpf.csproj" -c $Configuration @runtime -m:1 -p:SyncDevelopmentPlugins=false -o $destination
if ($LASTEXITCODE -ne 0) { throw 'Host publish failed' }
if ($DesktopOnly) {
    Select-CrsWindowsPayload $destination 'desktop' $symbols
}
if ($HostOnly) {
    $plugins = Join-Path $destination 'Plugins'
    New-Item -ItemType Directory -Force -Path $plugins | Out-Null
    [IO.File]::WriteAllText((Join-Path $plugins 'trusted-plugins.json'), '[]')
    Assert-CrsWindowsPayload $destination 'desktop-full' 200MB
    & (Join-Path $repo 'tools/desktop/Test-DesktopPackage.ps1') -DesktopDirectory $destination
    return
}
$nationalVersion = Get-CrsReleaseVersion 'crs.national-team'
$xueqiuVersion = Get-CrsReleaseVersion 'crs.xueqiu-watch'
$definitions = @(
    @{Id='crs.national-team';Version=$nationalVersion;PublishScript='Publish-NationalTeamPackage.ps1';DesktopProject='NationalTeam/CRS.Plugins.NationalTeamWatch'}
    @{Id='crs.xueqiu-watch';Version=$xueqiuVersion;PublishScript='Publish-XueqiuWatchPackage.ps1';DesktopProject='XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf'}
)
if ($IncludeDemo) { $definitions += @{Id='crs.demo';Version='1.0.0';DesktopProject='CRS.Plugins.Demo'} }
$index = @()
foreach ($definition in $definitions) {
    $version=$definition.Version
    $relative = "$($definition.Id)/$version"
    $package = Join-Path $destination "Plugins/$relative"
    if (Test-Path -LiteralPath $package) { throw "Use a new output directory; immutable package already exists: $package" }
    if($definition.PublishScript -and -not $DesktopOnly){
        & (Join-Path $PSScriptRoot $definition.PublishScript) -OutputDirectory $package -Configuration $Configuration
    }else{
        # 桌面运行目录只打包桌面入口，Jobs 及其依赖随 Worker 安装。
        # 与独立插件发行相同，直接引用已发布的宿主组件，避免两套 obj 路径生成不同指纹。
        $references=if ($DesktopOnly) {
            @('-p:DisableTransitiveProjectReferences=true',"-p:DesktopPluginHostDirectory=$destination","-p:PluginReleaseCommonDirectory=$destination")
        } else { @() }
        dotnet publish (Join-Path $repo "src/Plugins/$($definition.DesktopProject)") -c $Configuration --no-restore -m:1 @references -o $package
    }
    if ($LASTEXITCODE -ne 0) { throw 'Plugin publish failed' }
    $entryName = if ($definition.Id -eq 'crs.national-team') { 'CRS.Plugins.NationalTeamWatch.dll' } else { 'CRS.Plugins.XueqiuWatch.Wpf.dll' }
    $entryPath = Join-Path $package $entryName
    $actualVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($entryPath).ProductVersion.Split('+')[0]
    $manifest = Get-Content -LiteralPath (Join-Path $package 'plugin.json') -Raw | ConvertFrom-Json
    if ($actualVersion -cne $version -or $manifest.version -cne $version) {
        throw "插件版本不一致：$($definition.Id) expected=$version assembly=$actualVersion manifest=$($manifest.version)"
    }
    # 预览针对Windows x64；生成可信文件索引前删除其他平台的原生资源。
    # 保留可移植依赖描述，运行时只解析当前平台需要的原生文件。
    $runtimeDirectory = Join-Path $package 'runtimes'
    if (!$DesktopOnly -and (Test-Path -LiteralPath $runtimeDirectory)) {
        Get-ChildItem -LiteralPath $runtimeDirectory -Directory | Where-Object Name -ne 'win-x64' | ForEach-Object {
            $targetPath = [IO.Path]::GetFullPath($_.FullName)
            $packageBoundary = [IO.Path]::GetFullPath($package).TrimEnd('\') + '\'
            if (-not $targetPath.StartsWith($packageBoundary, [StringComparison]::OrdinalIgnoreCase)) { throw 'Runtime prune path outside package' }
            if ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse point in publish output' }
            Remove-Item -LiteralPath $targetPath -Recurse -Force
        }
    }
    # Native NuGet symbols can still copy to publish output with DebugType=None.
    # Prune before computing any plugin hashes, never mutate the trusted package afterwards.
    if ($DesktopOnly) {
        Select-CrsWindowsPayload $package $definition.Id $symbols
        foreach ($library in Get-ChildItem -LiteralPath $package -File -Filter '*.dll') {
            $shared=Join-Path $destination $library.Name
            if ((Test-Path -LiteralPath $shared) -and (Get-FileHash -LiteralPath $shared).Hash -ne (Get-FileHash -LiteralPath $library.FullName).Hash) {
                throw "预装插件与宿主共享组件指纹不一致：$($library.Name)"
            }
        }
    }
    $hashes = [ordered]@{}
    Get-ChildItem -LiteralPath $package -Recurse -File | ForEach-Object {
        $name = [IO.Path]::GetRelativePath($package, $_.FullName).Replace('\','/')
        $hashes[$name] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    }
    $index += @{Directory=$relative;Sha256=$hashes}
}
if ($DesktopOnly) { Assert-CrsWindowsPayload $destination 'desktop-full' 200MB }
# 此脚本只用于开发包装；生产必须把宿主所有的索引绑定到经过验证的发行链。
ConvertTo-Json -InputObject @($index) -Depth 8 | Set-Content -LiteralPath (Join-Path $destination 'Plugins/trusted-plugins.json') -Encoding utf8
Write-Output "Development preview package: $destination"
