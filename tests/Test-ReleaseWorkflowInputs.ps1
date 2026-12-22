#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$tools = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/background'
$validate = Join-Path $tools 'Test-WorkerReleaseVersions.ps1'
& $validate -ExpectedVersion '2.0.6' -ActualVersion '2.0.6' -UpgradeFromVersions @('2.0.5','2.0.4')
foreach ($case in @(
    @{Target='2.0.6'; Actual='2.0.5'; Sources=@('2.0.4'); Error='must match'},
    @{Target='2.0.6'; Actual='2.0.6'; Sources=@('2.0.6'); Error='strictly older'},
    @{Target='2.0.6'; Actual='2.0.6'; Sources=@('2.0.7'); Error='strictly older'},
    @{Target='2.0.6'; Actual='2.0.6'; Sources=@('2.0.5',''); Error='Invalid upgrade_from'},
    @{Target='2.0.6'; Actual='2.0.6'; Sources=@(); Error='at least one'}
)) {
    $rejected = $false
    try { & $validate -ExpectedVersion $case.Target -ActualVersion $case.Actual -UpgradeFromVersions $case.Sources }
    catch { $rejected = $_.Exception.Message.Contains($case.Error) }
    if (!$rejected) { throw "Worker release guard failed: $($case.Error)" }
}
& $validate -ExpectedVersion '2.0.11' -ActualVersion '2.0.11' -MinimumUpgradeFromVersion '2.0.5'
foreach ($minimum in @('2.0.11','2.0.12','1.0.5','2.1.0','invalid')) {
    $rejected = $false
    try { & $validate -ExpectedVersion '2.0.11' -ActualVersion '2.0.11' -MinimumUpgradeFromVersion $minimum }
    catch { $rejected = $_.Exception.Message -match 'minimumUpgradeFromVersion' }
    if (!$rejected) { throw "Invalid minimum upgrade version accepted: $minimum" }
}
Write-Host 'PASS Worker release version and minimum compatibility guards.'

# The workflow that actually publishes the Windows EXE must supply the same
# real database acceptance helper as the Worker recovery CI, not just its package.
$workflowPath = Join-Path (Split-Path -Parent $PSScriptRoot) '.github/workflows/worker-release.yml'
$workflow = Get-Content -LiteralPath $workflowPath -Raw
$candidate = [regex]::Match($workflow, '(?ms)^  candidate:\s*\r?\n(?<body>.*?)^  publish:').Groups['body'].Value
$buildIndex = $candidate.IndexOf('dotnet build tests/CRS.Tests.Background/CRS.Tests.Background.csproj')
$auditIndex = $candidate.IndexOf('./tests/Test-WorkerWindowsSetup.ps1')
if ($buildIndex -lt 0 -or $auditIndex -le $buildIndex -or
    $candidate.Substring($auditIndex) -notmatch '-AcceptanceAssembly\s+\(Join-Path\s+\$PWD\s+''tests/CRS.Tests.Background/bin/Release/net10.0-windows/CRS.Tests.Background.dll''\)') {
    throw 'Worker release candidate must build and supply the real Windows acceptance helper before auditing the EXE.'
}
Write-Host 'PASS Worker release candidate supplies the real Windows acceptance helper.'

# A new dispatch can wait behind another publication which pushes a version commit.
# Resolve the branch only after the shared concurrency slot is acquired; never silently
# switch an explicit rerun to different source. All build jobs use the preflight SHA.
foreach ($component in 'worker','desktop','plugin') {
    $yaml = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) ".github/workflows/$component-release.yml") -Raw
    $preflight = [regex]::Match($yaml, '(?ms)^  preflight:\s*\r?\n(?<body>.*?)^  (?:package|release):').Groups['body'].Value
    if (!$preflight.Contains('ref: ${{ github.run_attempt == 1 && ''refs/heads/main'' || github.sha }}') -or
        !$preflight.Contains('fetch-depth: 0') -or
        !$yaml.Contains('ref: ${{ needs.preflight.outputs.commit || github.sha }}')) {
        throw "$component release must refresh main for new queued dispatches and pin the prepared source for builds."
    }
}
Write-Host 'PASS queued release checkout and prepared commit pinning.'

# Substitute gh in this local test: no network calls or Release modifications.
$root = Join-Path ([IO.Path]::GetTempPath()) ('CRS.ReleaseInputs-'+[guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
$asset = Join-Path $root 'setup.exe'
$checksums = Join-Path $root 'SHA256SUMS.txt'
$notes = "小财牛 Windows x64`n`n- Markdown bullet`n- C:\Program Files\CRS`n`n链接：[验收](https://example.com)"
$state = @{Invocations=0;NotesPath=$null}
function gh {
    $state.Invocations++
    $parameters = @($args)
    $index = [array]::IndexOf($parameters, '--notes-file')
    if ($index -lt 0 -or $parameters -contains '--notes' -or $parameters -contains $notes) { throw 'Multiline notes leaked into CLI arguments.' }
    $state.NotesPath = $parameters[$index+1]
    if ((Get-Content -LiteralPath $state.NotesPath -Raw -Encoding utf8) -cne $notes) { throw 'Release notes changed.' }
    if ($state.NotesPath.StartsWith($root + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'Notes entered the asset directory.' }
    if ($parameters -notcontains $asset -or $parameters -notcontains $checksums -or $parameters -notcontains $expectedFlag) { throw "Missing expected assets or release mode. args=$($parameters -join '|') asset=$asset checksums=$checksums expected=$expectedFlag" }
    if ($parameters -contains 'candidate' -or $parameters -contains '-') { throw 'Unexpected CLI argument.' }
    $global:LASTEXITCODE = 0
}
try {
    Set-Content -LiteralPath $asset -Value 'test fixture'
    "$( (Get-FileHash -LiteralPath $asset).Hash.ToLowerInvariant())  setup.exe" | Set-Content -LiteralPath $checksums -Encoding ascii
    $publish = Join-Path $tools 'Publish-VerifiedGitHubRelease.ps1'
    $params = @{ReleaseDirectory=$root;Tag='desktop-v1.0.9';Repository='example/test';Commit=('a'*40);Title='小财牛（无签名）';Notes=$notes}
    $expectedFlag = '--latest=false'
    & $publish @params -Mode publish
    if (Test-Path -LiteralPath $state.NotesPath) { throw 'Temporary notes file was not removed.' }
    $expectedFlag = '--draft'
    & $publish @params -Mode draft
    $expectedFlag = '--latest'
    & $publish @params -Mode publish -Latest
    Set-Content -LiteralPath $asset -Value 'tampered'
    $rejected = $false
    try { & $publish @params -Mode draft } catch { $rejected = $_.Exception.Message -match 'missing or changed' }
    if (!$rejected -or $state.Invocations -ne 3) { throw 'Modified asset reached gh.' }
    Write-Host 'PASS Release CLI uses verified assets and a separate UTF-8 notes file for all release modes.'
} finally {
    Remove-Item -LiteralPath $asset,$checksums -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $root -Force
}

