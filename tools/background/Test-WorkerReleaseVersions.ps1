#Requires -Version 7.4
[CmdletBinding(DefaultParameterSetName='Range')]
param(
    [Parameter(Mandatory)][string]$ExpectedVersion,
    [Parameter(Mandatory)][string]$ActualVersion,
    [Parameter(Mandatory,ParameterSetName='Legacy')][AllowEmptyCollection()][AllowEmptyString()][string[]]$UpgradeFromVersions,
    [Parameter(Mandatory,ParameterSetName='Range')][string]$MinimumUpgradeFromVersion
)
$ErrorActionPreference = 'Stop'
$pattern = '^[0-9]+\.[0-9]+\.[0-9]+$'
if ($ExpectedVersion -cnotmatch $pattern -or $ExpectedVersion -cne $ActualVersion) {
    throw "Worker release version '$ExpectedVersion' must match the actual version '$ActualVersion' (major.minor.patch)."
}
if ($PSCmdlet.ParameterSetName -eq 'Range') {
    if ($MinimumUpgradeFromVersion -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
        throw "Invalid minimumUpgradeFromVersion '$MinimumUpgradeFromVersion'. Expected major.minor.patch."
    }
    $target = [version]$ExpectedVersion
    $minimum = [version]$MinimumUpgradeFromVersion
    if ($minimum -ge $target -or $minimum.Major -ne $target.Major -or $minimum.Minor -ne $target.Minor -or
        $target.Build - $minimum.Build -gt 1000) {
        throw "minimumUpgradeFromVersion '$minimum' must be an earlier patch in the same Worker release series as '$target' (maximum 1000 patches)."
    }
    return
}
if ($UpgradeFromVersions.Count -eq 0) {
    throw "upgrade_from must list at least one verified version older than $ExpectedVersion."
}
foreach ($sourceVersion in $UpgradeFromVersions) {
    if ($sourceVersion -cnotmatch $pattern) {
        throw "Invalid upgrade_from version '$sourceVersion'. Use comma-separated major.minor.patch versions."
    }
    if ([version]$sourceVersion -ge [version]$ExpectedVersion) {
        throw "Invalid upgrade_from version '$sourceVersion': it must be strictly older than target '$ExpectedVersion', not the same or newer version."
    }
}
