#Requires -Version 7.4
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ArchivePath,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ArchiveSha256,
    [switch]$VerifyOnly,
    [ValidateRange(300,1800)][int]$StartupTimeoutSeconds=420
)
& (Join-Path $PSScriptRoot 'Update-WorkerPlugin.ps1') -PluginId 'crs.xueqiu-watch' @PSBoundParameters
