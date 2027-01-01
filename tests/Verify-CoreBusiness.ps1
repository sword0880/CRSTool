# 公开 CI 仅使用仓库合成资料。显式逐条检查退出码，避免后续成功掩盖前一项失败。
param(
    [ValidateSet('All','Build','Amounts','Trust','Compatibility','Quality','Extended')]
    [string]$Stage = 'All',
    [string]$Python = 'python'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
function Invoke-CoreCheck([string]$Project, [string]$Option) {
    $arguments = @('run','--project',"tests/CRS.Tests.$Project",'-c','Release','--no-build')
    if ($Option) { $arguments += @('--',$Option) }
    Write-Host ">>> $Project $Option"
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "$Project $Option failed ($LASTEXITCODE)" }
}
Push-Location $root
try {
    if ($Stage -in 'All','Build') {
        foreach ($project in 'Domain','Application','Infrastructure','Verification','Wpf') {
            $path = "tests/CRS.Tests.$project"
            dotnet restore $path --locked-mode
            if ($LASTEXITCODE -ne 0) { throw "Locked restore failed for $project" }
            dotnet build $path -c Release --no-restore -m:1
            if ($LASTEXITCODE -ne 0) { throw "Release build failed for $project" }
        }
    }
    if ($Stage -in 'All','Amounts') {
        & $Python tests/fixtures/core-amounts-v1/reference.py
        if ($LASTEXITCODE -ne 0) { throw 'Independent decimal reference failed' }
        Invoke-CoreCheck Domain
        Invoke-CoreCheck Application
        # Old callers passed an obsolete config directory and silently ran synthetic tests.
        foreach ($mode in '--verify-local-real','--verify-ibkr-real','--accept-real') {
            dotnet tests/CRS.Tests.Verification/bin/Release/net10.0-windows/CRS.Tests.Verification.dll $mode invalid obsolete invalid
            if ($LASTEXITCODE -ne 2) { throw "Malformed $mode invocation did not fail closed." }
        }
        Invoke-CoreCheck Verification
    }
    if ($Stage -in 'All','Trust') {
        foreach ($option in '--cross-module-synthetic','--futu-tax-provenance','--withholding-review',
            '--tax-trust','--calculation-commit','--performance-only','--ibkr-flex-only') {
            Invoke-CoreCheck Infrastructure $option
        }
        Invoke-CoreCheck Wpf '--tax-trust'
    }
    if ($Stage -in 'All','Compatibility') {
        foreach ($option in '--broker-source-facts','--tax-provenance','--broker-provenance') {
            Invoke-CoreCheck Infrastructure $option
        }
    }
    if ($Stage -eq 'Extended') {
        Invoke-CoreCheck Application '--extended-conservation'
    }
    if ($Stage -in 'All','Quality') {
        foreach ($option in '--performance-architecture','--core-architecture') {
            dotnet run --project tests/CRS.Tests.Domain -c Release --no-build -- $option $root
            if ($LASTEXITCODE -ne 0) { throw "Architecture check failed for $option" }
        }
        & "$PSScriptRoot/Verify-RoundingMutation.ps1"
    }
} finally { Pop-Location }
