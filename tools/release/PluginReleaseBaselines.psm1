#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$stable = '(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)'

function Get-CrsPublishedReleaseCatalog([string]$Repository, [scriptblock]$InvokeApi = {
    param([string]$Path)
    $response = gh api --paginate --slurp $Path
    @{ ExitCode = $LASTEXITCODE; Response = $response }
}) {
    if ($Repository -cnotmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw 'Invalid GitHub repository.' }
    $result = & $InvokeApi "repos/$Repository/releases?per_page=100"
    if ($result.ExitCode -ne 0) { throw 'Cannot discover published plugin host baselines.' }
    $pages = ConvertFrom-Json -InputObject ($result.Response -join "`n") -NoEnumerate -AsHashtable
    if ($pages -isnot [array] -or !$pages.Count) { throw 'Invalid GitHub release catalog.' }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($page in $pages) {
        if ($page -isnot [array]) { throw 'Invalid GitHub release page.' }
        foreach ($release in $page) {
            if ($release -isnot [Collections.IDictionary] -or $release.tag_name -isnot [string] -or
                $release.draft -isnot [bool] -or $release.prerelease -isnot [bool]) { throw 'Invalid GitHub release entry.' }
            if ($release.draft -or $release.prerelease) { continue }
            if (!$seen.Add($release.tag_name)) { throw "Duplicate published release $($release.tag_name)." }
            $release
        }
    }
}

function Get-CrsStableComponentReleases([object[]]$Catalog, [string]$Prefix) {
    $pattern = '^' + [regex]::Escape($Prefix) + '(' + $stable + ')$'
    @(foreach ($release in $Catalog) {
        if ($release.tag_name -cmatch $pattern) {
            [pscustomobject]@{ Version=[version]$Matches[1]; Tag=$release.tag_name; Assets=@($release.assets) }
        }
    }) | Sort-Object Version -Descending
}

function Find-CrsVerifiedAsset($Release, [string[]]$Names) {
    foreach ($name in $Names) {
        $assets = @($Release.Assets | Where-Object { $_.name -ceq $name })
        if (!$assets.Count) { continue }
        if ($assets.Count -ne 1 -or $assets[0].digest -cnotmatch '^sha256:[0-9a-f]{64}$') {
            throw "Missing or invalid published SHA-256 for $($Release.Tag)/$name."
        }
        return $assets[0]
    }
    return $null
}

function Resolve-CrsPluginHostBaselines([object[]]$Catalog) {
    $desktop = Get-CrsStableComponentReleases $Catalog 'desktop-v' | Select-Object -First 1
    $worker = Get-CrsStableComponentReleases $Catalog 'worker-v' | Select-Object -First 1
    if (!$desktop -or !$worker) { throw 'Both a stable published Desktop and Worker release are required. Publish the missing host first.' }
    $desktopAsset = Find-CrsVerifiedAsset $desktop @("CRS.Desktop.Wpf-$($desktop.Version)-win-x64.zip")
    $workerAsset = Find-CrsVerifiedAsset $worker @('CRS.Worker.Service-win-x64-unsigned.zip','CRS-Worker-Windows-Deploy.zip')
    if (!$desktopAsset -or !$workerAsset) {
        throw "Latest stable host release lacks a supported asset: Desktop $($desktop.Tag), Worker $($worker.Tag). Restore/publish the host asset; do not silently target an older version."
    }
    [pscustomobject]@{ Desktop=$desktop.Version.ToString(); Worker=$worker.Version.ToString();
        DesktopDigest=$desktopAsset.digest; WorkerDigest=$workerAsset.digest;
        DesktopAsset=$desktopAsset.name; WorkerAsset=$workerAsset.name }
}

function Find-CrsCompanionWorkerDeltas([object[]]$Catalog, [string]$PluginId, [string]$WorkerVersion,
    [string]$WorkerManifestSha256, [object[]]$Index) {
    if ($WorkerManifestSha256 -cnotmatch '^[a-fA-F0-9]{64}$' -or $WorkerVersion -cnotmatch "^$stable$") {
        throw 'Invalid Worker baseline identity.'
    }
    Import-Module (Join-Path $PSScriptRoot '../background/WorkerMaintenance.psm1')
    $null = Get-WorkerPluginUpdateProfile $PluginId
    $shortHash = $WorkerManifestSha256.Substring(0,12).ToLowerInvariant()
    foreach ($id in Get-WorkerPluginUpdateIds) {
        if ($id -ceq $PluginId) { continue }
        $entries = @($Index | Where-Object { $_.id -ceq $id })
        if (!$entries.Count) { continue } # Older hosts may not bundle every channel.
        if ($entries.Count -ne 1 -or $entries[0].version -cnotmatch "^$stable$") { throw "Invalid bundled version for $id." }
        $profile = Get-WorkerPluginUpdateProfile $id
        foreach ($release in (Get-CrsStableComponentReleases $Catalog $profile.Tag)) {
            if ($release.Version -le [version]$entries[0].version) { continue }
            $name = "CRS.$($profile.Name).Worker-$($release.Version)-worker-$WorkerVersion-$shortHash-win-x64.zip"
            $asset = Find-CrsVerifiedAsset $release @($name)
            if ($asset) {
                [pscustomobject]@{ PluginId=$id; Version=$release.Version.ToString(); Tag=$release.Tag; Asset=$asset.name; Digest=$asset.digest }
                break
            }
        }
    }
}

function Assert-CrsPinnedAsset($Release, [string]$Tag, [string]$Name, [string]$Digest) {
    if ($Release.tag_name -cne $Tag -or $Release.draft -isnot [bool] -or $Release.draft -or
        $Release.prerelease -isnot [bool] -or $Release.prerelease -or
        $Digest -cnotmatch '^sha256:[0-9a-f]{64}$') { throw "Invalid baseline release $Tag." }
    $asset = Find-CrsVerifiedAsset $Release @($Name)
    if (!$asset -or $asset.digest -cne $Digest) { throw "Baseline asset changed: $Tag/$Name." }
}

# Check the published source tag before preparing a version commit. The build still
# compiles against the verified archive and tests the resulting plugin separately.
function Assert-CrsRoutedReadHost([string]$Revision) {
    $requirements = @{
        'Abstractions/Contracts.cs' = 'interface IRoutedPrivateReadSession'
        'PluginHost/BackgroundPluginCatalog.cs' = 'ReadViaJobRouteAsync'
        'PluginHost/IsolatedPluginSession.cs' = 'ReadViaJobRouteAsync'
        'PluginRunner/SupervisedRunner.cs' = 'RoutedPrivateRead'
        'Service/Runtime/Queries/BackgroundRuntime.Queries.cs' = 'ReadViaJobRouteAsync'
    }
    foreach ($entry in $requirements.GetEnumerator()) {
        git grep -q -F -e $entry.Value $Revision -- "src/Worker/CRS.Worker.$($entry.Key)"
        if ($LASTEXITCODE -eq 1) {
            throw "Xueqiu requires IRoutedPrivateReadSession and routed reads in the full Worker. Incompatible baseline: $Revision ($($entry.Key)). No plugin version prepared."
        }
        if ($LASTEXITCODE) { throw "Cannot inspect Worker source at $Revision." }
    }
}

Export-ModuleMember -Function Assert-CrsRoutedReadHost,Assert-CrsPinnedAsset,Get-CrsPublishedReleaseCatalog,Resolve-CrsPluginHostBaselines,Find-CrsCompanionWorkerDeltas
