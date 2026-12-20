#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$temp = [IO.Directory]::CreateTempSubdirectory('crs-symbol-test-').FullName
try {
    $nested = Join-Path $temp 'runtimes/win-x64/native'
    $null = New-Item -ItemType Directory -Path $nested -Force
    $debugFiles = @('libSkiaSharp.pdb','native.PDB','example.dll.mdb')
    $preservedFiles = @('libSkiaSharp.dll','deploy.ps1','data.mdb','manifest.json')
    foreach ($name in ($debugFiles + $preservedFiles)) {
        Set-Content -LiteralPath (Join-Path $nested $name) -Value $name
    }
    $before = @{}
    foreach ($name in $preservedFiles) {
        $before[$name] = (Get-FileHash -LiteralPath (Join-Path $nested $name)).Hash
    }
    & (Join-Path $PSScriptRoot 'Remove-DesktopPublishSymbols.ps1') -PublishDirectory $temp
    foreach ($name in $debugFiles) {
        if (Test-Path -LiteralPath (Join-Path $nested $name)) { throw "Debug symbol was not removed: $name" }
    }
    foreach ($name in $preservedFiles) {
        if ((Get-FileHash -LiteralPath (Join-Path $nested $name)).Hash -ne $before[$name]) {
            throw "Non-symbol file was modified or deleted: $name"
        }
    }
    Import-Module (Join-Path $PSScriptRoot '../background/WorkerMaintenance.psm1') -Force
    $rejected = $false
    try { Assert-WorkerNoDeploymentScripts $temp } catch { $rejected = $_.Exception.Message -match 'deploy\.ps1' }
    if (!$rejected) { throw 'Symbol pruning must not hide forbidden deployment scripts from the release audit.' }
    Write-Host 'PASS native debug symbols are pruned without hiding forbidden scripts or changing other payload files.'
} finally {
    [IO.Directory]::Delete($temp, $true)
}
