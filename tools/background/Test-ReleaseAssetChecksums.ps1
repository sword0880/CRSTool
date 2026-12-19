#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReleaseDirectory
)
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $ReleaseDirectory).FullName
$entries = @(Get-ChildItem -LiteralPath $root -Force)
if ($entries | Where-Object { $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }) {
    throw 'Release asset directory must contain only ordinary files.'
}
$manifest = Join-Path $root 'SHA256SUMS.txt'
$expected = @{}
foreach ($line in Get-Content -LiteralPath $manifest) {
    if ($line -notmatch '^(?<hash>[0-9a-f]{64})  (?<name>[A-Za-z0-9._-]+)$') {
        throw "Invalid release checksum entry: $line"
    }
    $name = $Matches.name
    $hash = $Matches.hash
    if ($name -in @('.', '..', 'SHA256SUMS.txt') -or $expected.ContainsKey($name)) {
        throw "Duplicate or reserved release asset: $name"
    }
    $expected[$name] = $hash
}
if ($expected.Count -eq 0 -or $entries.Count -ne ($expected.Count + 1)) {
    throw 'Release asset count does not match SHA256SUMS.txt.'
}
foreach ($entry in $entries) {
    if ($entry.Name -eq 'SHA256SUMS.txt') { continue }
    if (!$expected.ContainsKey($entry.Name) -or
        (Get-FileHash -LiteralPath $entry.FullName -Algorithm SHA256).Hash -ne $expected[$entry.Name]) {
        throw "Release asset missing or changed: $($entry.Name)"
    }
}
Write-Host "PASS verified $($expected.Count) release assets."
