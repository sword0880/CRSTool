#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExpectedVersion,
    [Parameter(Mandatory)][string]$ActualVersion,
    [Parameter(Mandatory)][AllowEmptyCollection()][AllowEmptyString()][string[]]$UpgradeFromVersions
)
$ErrorActionPreference = 'Stop'
$pattern = '^[0-9]+\.[0-9]+\.[0-9]+$'
if ($ExpectedVersion -cnotmatch $pattern -or $ExpectedVersion -cne $ActualVersion) {
    throw "Worker release version '$ExpectedVersion' must match the actual version '$ActualVersion' (major.minor.patch)."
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
