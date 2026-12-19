#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDirectory
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot '../background/WorkerMaintenance.psm1') -Force
$root = (Get-Item -LiteralPath $PublishDirectory -ErrorAction Stop).FullName
# Enumerate the whole tree first: Get-WorkerFiles rejects links before any removal.
# Only standard debugging symbols are removed, never scripts, DLLs, databases or logs.
$symbols = @(Get-WorkerFiles $root | Where-Object {
    $_.Extension -ieq '.pdb' -or $_.Name -imatch '\.(dll|exe)\.mdb$'
})
foreach ($symbol in $symbols) {
    Remove-Item -LiteralPath $symbol.FullName -Force -ErrorAction Stop
}
Write-Host "Removed $($symbols.Count) debug symbol files from $root"
