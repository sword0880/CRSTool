#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DesktopDirectory,
    [Parameter(Mandatory)][string]$PluginVersion,
    [Parameter(Mandatory)][string]$OutputDirectory
)
& (Join-Path $PSScriptRoot 'New-DesktopPluginRelease.ps1') -PluginId 'crs.xueqiu-watch' @PSBoundParameters
