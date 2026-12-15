#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$BaselineManifestSha256,
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')][string]$PluginVersion,
    [Parameter(Mandatory)][string]$OutputDirectory
)
& (Join-Path $PSScriptRoot 'New-WorkerPluginRelease.ps1') -PluginId 'crs.xueqiu-watch' @PSBoundParameters
