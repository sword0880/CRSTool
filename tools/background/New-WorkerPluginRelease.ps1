#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('crs.xueqiu-watch','crs.national-team')][string]$PluginId,
    [Parameter(Mandatory)][string]$BaselineDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$BaselineManifestSha256,
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')][string]$PluginVersion,
    [Parameter(Mandatory)][string]$OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'WorkerMaintenance.psm1') -Force
$baseline=[IO.Path]::GetFullPath($BaselineDirectory)
$base=Test-WorkerPackage $baseline -ExpectedManifestSha256 $BaselineManifestSha256
$profile=Get-WorkerPluginUpdateProfile $PluginId
$old=Get-WorkerPluginIndex $baseline $PluginId
if ($base.development -ne $false) { throw '独立插件发行需要正式 Worker 基线。' }
if ([Version]$PluginVersion -le [Version]$old.Entry.version) {
    throw "后台插件版本必须递增：$PluginId baseline=$($old.Entry.version), candidate=$PluginVersion, Worker=$($base.version)"
}
if ((Get-WorkerStorageMigrationSeconds $base) -ne 0) { throw '独立插件发行不允许使用含存储迁移的 Worker 基线。' }
$output=[IO.Path]::GetFullPath($OutputDirectory)
Assert-WorkerNoLinks $output
if ((Test-Path -LiteralPath $output) -or
    $output.StartsWith($baseline.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) { throw '需要基线之外的新发布目录。' }

$runner=Get-WorkerChild $baseline 'Runner'
$repo=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$project=Join-Path $repo "src/Plugins/$($profile.Project)"
$previousPlugin=Get-WorkerChild $baseline ($old.Prefix.TrimEnd('/'))
$temp=[IO.Directory]::CreateTempSubdirectory('crs-worker-plugin-').FullName
try {
    $delta=Get-WorkerChild $temp 'delta'
    $directory="$PluginId/$PluginVersion"
    $prefix="Plugins/$directory/"
    $plugin=Get-WorkerChild $delta ("Plugins/$directory")
    $build=Get-WorkerChild $temp 'build'
    dotnet publish $project -c Release --no-restore --no-self-contained -m:1 -o $plugin -p:DisableTransitiveProjectReferences=true "-p:WorkerPluginVersion=$PluginVersion" "-p:WorkerPluginHostDirectory=$runner" "-p:WorkerPluginBaselineDirectory=$previousPlugin" "-p:PluginReleaseCommonDirectory=$runner" "-p:WorkerPluginOutput=$build"
    if ($LASTEXITCODE -ne 0) { throw '后台插件构建失败。' }

    $entry=Get-WorkerChild $plugin $profile.Assembly
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($entry).ProductVersion.Split('+')[0] -cne $PluginVersion) {
        throw '后台插件的构建版本与发行版本不一致。'
    }
    $shared = @('CRS.Worker.Abstractions.dll','CRS.Common.dll')
    if (Test-Path -LiteralPath (Join-Path $runner 'CRS.Maintenance.Contracts.dll')) {
        $shared += 'CRS.Maintenance.Contracts.dll'
    }
    if (Test-Path -LiteralPath (Join-Path $runner 'CRS.FinancialData.Contracts.dll')) {
        $shared += 'CRS.FinancialData.Contracts.dll'
    }
    if (Test-Path -LiteralPath (Join-Path $runner 'CRS.Timing.dll')) {
        $shared += 'CRS.Timing.dll'
    }
    if (Test-Path -LiteralPath (Join-Path $runner 'CRS.Serialization.dll')) {
        $shared += 'CRS.Serialization.dll'
    }
    if (Test-Path -LiteralPath (Join-Path $runner 'CRS.Text.dll')) {
        $shared += 'CRS.Text.dll'
    }
    if (Test-Path -LiteralPath (Join-Path $runner 'CRS.Net.Http.dll')) {
        $shared += 'CRS.Net.Http.dll'
    }
    if (Test-Path -LiteralPath (Join-Path $runner 'CRS.Concurrency.dll')) {
        $shared += 'CRS.Concurrency.dll'
    }
    if (Test-Path -LiteralPath (Join-Path $runner 'CRS.Storage.Files.dll')) {
        $shared += 'CRS.Storage.Files.dll'
    }
    foreach ($name in $shared) {
        if ((Get-FileHash -LiteralPath (Get-WorkerChild $plugin $name)).Hash -ne
            (Get-FileHash -LiteralPath (Get-WorkerChild $runner $name)).Hash) { throw "后台插件与基线共享组件不匹配：$name" }
    }
    $manifest = & (Join-Path $PSScriptRoot 'Get-WorkerPluginManifest.ps1') -Path (Join-Path $repo "src/Plugins/$($profile.Manifest)") -Version $PluginVersion
    Write-WorkerJson (Get-WorkerChild $plugin 'plugin.json') $manifest

    $candidate=Get-Content -LiteralPath (Get-WorkerChild $baseline 'release.json') -Raw | ConvertFrom-Json -AsHashtable
    $null=$candidate.Remove('xueqiuPluginUpgradeFromSha256')
    $null=$candidate.Remove('nationalTeamPluginUpgradeFromSha256')
    $candidate[$profile.Marker]=$BaselineManifestSha256.ToUpperInvariant()
    foreach ($name in @($candidate.files.Keys)) {
        if ($name.StartsWith($old.Prefix,[StringComparison]::Ordinal)) { $null=$candidate.files.Remove($name) }
    }
    Import-Module (Join-Path $repo 'tools/release/WindowsPayload.psm1') -Force
    $symbols=if($env:CRS_SYMBOLS_ROOT){$env:CRS_SYMBOLS_ROOT}else{"$OutputDirectory.symbols"}
    Select-CrsWindowsPayload $plugin "$PluginId-worker" $symbols
    Assert-WorkerNoDeploymentScripts $plugin
    $hashes=[ordered]@{}
    foreach ($file in Get-WorkerFiles $plugin) {
        $relative=[IO.Path]::GetRelativePath($plugin,$file.FullName).Replace('\','/')
        if ($relative -match '\.(?:pfx|p12|key|db|sqlite3?|bak|log|crsvault|crsbak)$' -or $relative -match '\.Wpf\.dll$') {
            throw "后台插件包包含范围外的文件：$relative"
        }
        $hash=(Get-FileHash -LiteralPath $file.FullName).Hash
        $hashes[$relative]=$hash
        $candidate.files[$prefix+$relative]=$hash
    }
    $index=foreach ($item in $old.Index) {
        if ($item.id -ceq $PluginId) {
            [ordered]@{id=$PluginId;version=$PluginVersion;directory=$directory;files=$hashes}
        } else { $item }
    }
    $indexPath=Get-WorkerChild $delta 'trusted-background-plugins.json'
    Write-WorkerJson $indexPath @($index)
    $candidate.files['trusted-background-plugins.json']=(Get-FileHash -LiteralPath $indexPath).Hash
    Write-WorkerJson (Get-WorkerChild $delta 'release.json') $candidate
    $null=Assert-WorkerPluginCandidate $baseline $delta $base $candidate $BaselineManifestSha256 $PluginId

    $null=[IO.Directory]::CreateDirectory($output)
    $shortHash=$BaselineManifestSha256.Substring(0,12).ToLowerInvariant()
    $name="CRS.$($profile.Name).Worker-$PluginVersion-worker-$($base.version)-$shortHash-win-x64.zip"
    $archive=Get-WorkerChild $output $name
    [IO.Compression.ZipFile]::CreateFromDirectory($delta,$archive,'Optimal',$false)
    Assert-CrsWindowsArchive $archive
    if ((Get-Item -LiteralPath $archive).Length -gt 256MB) { throw '后台插件 ZIP 超出维护工具限制。' }
    $hash=(Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Get-WorkerChild $output 'SHA256SUMS.txt'),"$hash  $name`n",[Text.Encoding]::ASCII)
    [pscustomobject]@{ Tag="$($profile.Tag)$PluginVersion"; Archive=$archive; ArchiveSha256=$hash }
} finally {
    $null=@(Get-WorkerFiles $temp)
    [IO.Directory]::Delete($temp,$true)
}
