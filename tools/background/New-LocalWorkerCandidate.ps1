#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][version]$MinimumUpgradeFromVersion,
    [Parameter(Mandatory)][string]$MihomoArchive,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$root = [IO.Path]::GetFullPath($OutputDirectory)
$engine = (Get-Item -LiteralPath $MihomoArchive).FullName
if (Test-Path -LiteralPath $root) { throw '本地候选需要新目录。' }
if ($Version.Build -lt 0 -or $Version.Revision -ge 0 -or $MinimumUpgradeFromVersion.Build -lt 0 -or
    $MinimumUpgradeFromVersion.Revision -ge 0 -or $MinimumUpgradeFromVersion -gt $Version) { throw '升级版本范围无效。' }

# 摘要覆盖实际工作树字节，包括未跟踪的新源码。忽略输出、用户配置和说明文档。
function Get-WorkerSourceIdentity {
    $head = git -C $repo rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw '无法读取源码版本。' }
    [string[]]$paths = git -C $repo -c core.quotepath=false ls-files --cached --others --exclude-standard --deduplicate -- src tests tools '*.props' '*.targets' global.json NuGet.Config CRS.sln
    if ($LASTEXITCODE -ne 0 -or !$paths) { throw '无法枚举源码。' }
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    $lines = [Text.StringBuilder]::new()
    $count = 0
    foreach ($path in $paths) {
        if ($path.EndsWith('.md',[StringComparison]::OrdinalIgnoreCase)) { continue }
        if ($path.StartsWith('"')) { throw '源码路径含无法确认的转义字符。' }
        $file = Join-Path $repo $path
        if (![IO.File]::Exists($file)) { continue }
        $null = $lines.Append((Get-FileHash -LiteralPath $file).Hash).Append('  ').Append($path).Append("`n")
        $count++
    }
    $digest = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($lines.ToString()))
    [ordered]@{ Commit=$head; WorkingTreeSha256=[Convert]::ToHexString($digest); FileCount=$count
        EngineSha256=(Get-FileHash -LiteralPath $engine).Hash }
}

Push-Location $repo
try {
    $sdk = dotnet --version
    if ($LASTEXITCODE -ne 0) { throw '无法读取 SDK 版本。' }
    $before = Get-WorkerSourceIdentity
    $worker = Join-Path $root 'worker'
    $release = Join-Path $root 'release'
    $candidate = Join-Path $root 'candidate'
    & ./tests/Publish-BackgroundService.ps1 -SelfContained -ManagedDeployment -WorkerBuildVersion $Version.ToString() -MihomoArchive $engine -OutputDirectory $worker
    & ./tools/background/New-WorkerGitHubRelease.ps1 -PackageDirectory $worker -ExpectedVersion $Version.ToString() -MinimumUpgradeFromVersion $MinimumUpgradeFromVersion.ToString() -OutputDirectory $release
    $zip = Get-Item -LiteralPath (Join-Path $release 'CRS.Worker.Service-win-x64-unsigned.zip')
    [IO.Compression.ZipFile]::ExtractToDirectory($zip.FullName, $candidate)
    Import-Module ./tools/background/WorkerMaintenance.psm1 -Force
    $manifest = (Get-FileHash -LiteralPath (Join-Path $candidate 'release.json')).Hash
    $verified = Test-WorkerPackage $candidate -ExpectedManifestSha256 $manifest
    if ($verified.version -cne $Version.ToString()) { throw '发行版本不符。' }
    $after = Get-WorkerSourceIdentity
    if (($before | ConvertTo-Json) -cne ($after | ConvertTo-Json)) { throw '构建输入发生变化，请重新生成候选。' }
    $index = Join-Path $candidate 'trusted-background-plugins.json'
    $record = [ordered]@{
        Format=1; BuiltUtc=[DateTimeOffset]::UtcNow; Source=$before; Sdk=$sdk
        Version=$verified.version; MinimumUpgradeFromVersion=$MinimumUpgradeFromVersion.ToString()
        Configuration='Release'; Runtime='win-x64'; SelfContained=$true; ManagedDeployment=$true; Signed=$false
        ManifestSha256=$manifest; ArchiveSha256=(Get-FileHash -LiteralPath $zip.FullName).Hash
        PluginIndexSha256=(Get-FileHash -LiteralPath $index).Hash
        Plugins=@(Get-Content -Raw -LiteralPath $index | ConvertFrom-Json | Select-Object id,version)
    }
    # 证据与发行目录分离，不修改校验过的发行包，不作为生产签名。
    $record | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $root 'build-evidence.json') -Encoding utf8NoBOM
    Write-Output "本地候选清单 SHA-256 $manifest"
} finally { Pop-Location }
