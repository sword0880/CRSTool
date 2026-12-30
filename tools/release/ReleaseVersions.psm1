#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$script:Root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script:Profiles = @{
    desktop = @{ Tag='desktop-v'; Xml=@('src/Desktop/CRS.Desktop.Wpf/CRS.Desktop.Wpf.csproj') }
    worker = @{ Tag='worker-v'; Xml=@('src/Worker/WorkerVersion.props') }
    'crs.national-team' = @{ Tag='plugin-national-team-v'; Manifest='src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/plugin.json'; Xml=@('src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/CRS.Plugins.NationalTeamWatch.csproj','src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs/CRS.Plugins.NationalTeam.Jobs.csproj') }
    'crs.xueqiu-watch' = @{ Tag='plugin-xueqiu-watch-v'; Manifest='src/Plugins/XueqiuWatch/plugin.json'; Xml=@('src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/CRS.Plugins.XueqiuWatch.Wpf.csproj','src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/CRS.Plugins.XueqiuWatch.Jobs.csproj') }
    'crs.equity-research' = @{ Tag='plugin-equity-research-v'; Manifest='src/Plugins/EquityResearch/plugin.json'; Xml=@('src/Plugins/EquityResearch/CRS.Plugins.EquityResearch.Wpf/CRS.Plugins.EquityResearch.Wpf.csproj','src/Plugins/EquityResearch/CRS.Plugins.EquityResearch.Jobs/CRS.Plugins.EquityResearch.Jobs.csproj') }
}
function Get-CrsReleaseProfile([string]$Component) {
    if (!$script:Profiles.ContainsKey($Component)) { throw "Unknown release component '$Component'." }
    $script:Profiles[$Component]
}
function ConvertTo-CrsVersion([string]$Value) {
    if ($Value -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') { throw "Invalid release version '$Value'. Expected X.Y.Z." }
    $version = [version]$Value
    if ($version.Major -gt 65534 -or $version.Minor -gt 65534 -or $version.Build -gt 65534) { throw 'Version exceeds assembly version bounds.' }
    $version
}
function Get-CrsReleaseVersion([string]$Component, [string]$RepositoryRoot=$script:Root) {
    $profile = Get-CrsReleaseProfile $Component
    $versions = @(foreach ($relative in $profile.Xml) {
        $xml = [xml](Get-Content -Raw -LiteralPath (Join-Path $RepositoryRoot $relative))
        $nodes = @($xml.SelectNodes('/Project/PropertyGroup[not(@Condition)]/Version[not(@Condition)]'))
        if ($nodes.Count -ne 1) { throw "Expected one unconditional Version in $relative." }
        $nodes[0].InnerText
    })
    if ($profile.Manifest) {
        $versions += (Get-Content -Raw -LiteralPath (Join-Path $RepositoryRoot $profile.Manifest) | ConvertFrom-Json).version
    }
    foreach ($v in $versions) { $null = ConvertTo-CrsVersion $v }
    if (@($versions | Select-Object -Unique).Count -ne 1) { throw "Version mirrors disagree for $Component`: $($versions -join ', ')." }
    $versions[0]
}
function Resolve-CrsReleaseVersion([string]$Component, [AllowEmptyString()][string]$RequestedVersion, [string]$RepositoryRoot=$script:Root) {
    $actual = Get-CrsReleaseVersion $Component $RepositoryRoot
    if ($RequestedVersion -and $RequestedVersion -cne $actual) { throw "Requested $Component version '$RequestedVersion' does not match prepared source version '$actual'. Run Prepare CRS Release first." }
    $actual
}
function New-CrsReleaseVersionPlan {
    param([string]$Component,[ValidateSet('patch','minor','major','custom')][string]$Bump='patch',
        [string]$CustomVersion,[string[]]$UsedVersions=@(),[string[]]$DraftVersions=@(),[string]$RepositoryRoot=$script:Root)
    $profile = Get-CrsReleaseProfile $Component
    $current = ConvertTo-CrsVersion (Get-CrsReleaseVersion $Component $RepositoryRoot)
    $used = @($UsedVersions | ForEach-Object { ConvertTo-CrsVersion $_ } | Sort-Object -Descending -Unique)
    $drafts = @($DraftVersions | ForEach-Object { ConvertTo-CrsVersion $_ })
    if ($drafts -contains $current) { throw "A draft already exists for $($profile.Tag)$current. Reuse the verified draft; do not bump on retry." }
    $latest = if ($used.Count) { $used[0] } else { $null }
    if ($Bump -eq 'custom') {
        $target = ConvertTo-CrsVersion $CustomVersion
        if ($target -lt $current -or ($latest -and $target -le $latest)) { throw 'Custom version must not go backwards or reuse a released version.' }
    } elseif (!$latest) { $target = $current }
    else {
        $next = switch ($Bump) {
            patch { [version]::new($latest.Major,$latest.Minor,$latest.Build+1) }
            minor { [version]::new($latest.Major,$latest.Minor+1,0) }
            major { [version]::new($latest.Major+1,0,0) }
        }
        $target = if ($current -gt $next) { $current } else { $next }
    }
    $null = ConvertTo-CrsVersion $target.ToString()
    if ($drafts -contains $target) { throw "A draft already reserves $($profile.Tag)$target. Reuse it." }
    [pscustomobject]@{Component=$Component; Current=$current.ToString(); Version=$target.ToString(); Tag="$($profile.Tag)$target"; Changed=($target -ne $current); Files=@($profile.Xml)+@(if($profile.Manifest){$profile.Manifest})}
}
function Set-CrsReleaseVersion([string]$Component,[string]$Version,[string]$RepositoryRoot=$script:Root) {
    $null = ConvertTo-CrsVersion $Version
    $current = Get-CrsReleaseVersion $Component $RepositoryRoot
    if ([version]$Version -lt [version]$current) { throw 'Version cannot move backwards.' }
    if ($Version -ceq $current) { return }
    $profile = Get-CrsReleaseProfile $Component
    foreach ($relative in $profile.Xml) {
        $path = Join-Path $RepositoryRoot $relative
        $raw = [IO.File]::ReadAllText($path)
        $pattern = '<Version>' + [regex]::Escape($current) + '</Version>'
        if ([regex]::Matches($raw,$pattern).Count -ne 1) { throw "Ambiguous version in $relative." }
        [IO.File]::WriteAllText($path, [regex]::Replace($raw,$pattern,"<Version>$Version</Version>"), [Text.UTF8Encoding]::new($false))
    }
    if ($profile.Manifest) {
        $path = Join-Path $RepositoryRoot $profile.Manifest
        $raw = [IO.File]::ReadAllText($path)
        $pattern = '("version"\s*:\s*")' + [regex]::Escape($current) + '(")'
        if ([regex]::Matches($raw,$pattern).Count -ne 1) { throw "Ambiguous version in $($profile.Manifest)." }
        [IO.File]::WriteAllText($path, [regex]::Replace($raw,$pattern,('${1}'+$Version+'${2}')), [Text.UTF8Encoding]::new($false))
    }
    if ((Get-CrsReleaseVersion $Component $RepositoryRoot) -cne $Version) { throw 'Prepared version verification failed.' }
}
Export-ModuleMember -Function Get-CrsReleaseProfile,Get-CrsReleaseVersion,Resolve-CrsReleaseVersion,New-CrsReleaseVersionPlan,Set-CrsReleaseVersion
