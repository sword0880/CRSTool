#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
# 直接运行工作流的只读步骤。替身只接受查询与下载，禁止测试意外创建发行。
$workflow = Get-Content -LiteralPath "$PSScriptRoot/../.github/workflows/plugin-release.yml" -Raw
$step = [regex]::Match($workflow, '(?ms)^      - name: Read back and verify published plugin release\r?\n.*?^        run: \|\r?\n(?<code>(?:          [^\n]*\n|\r?\n)+)')
if (!$step.Success) { throw '找不到插件发布回读步骤。' }
$readback = [scriptblock]::Create(($step.Groups['code'].Value -replace '(?m)^          ', ''))
$temp = [IO.Directory]::CreateTempSubdirectory('CRS-readback-')
$variables = 'RUNNER_TEMP','GITHUB_STEP_SUMMARY','PLUGIN_RELEASE_TAG','EXPECTED_COMMIT','GITHUB_REPOSITORY'
$saved = @{}
foreach ($key in $variables) { $saved[$key] = [Environment]::GetEnvironmentVariable($key) }
function gh {
    $global:LASTEXITCODE = 0
    if ($args[0] -eq 'api' -and $args[1] -like '*/commits/*') { return $resolvedCommit }
    if ($args[0] -eq 'api' -and $args[1] -like '*/releases/tags/*') { return $publication }
    if ($args[0] -ne 'release' -or $args[1] -ne 'download') { throw '测试拒绝非只读命令。' }
    $name = $args[[array]::IndexOf($args,'--pattern') + 1]
    $dir = $args[[array]::IndexOf($args,'--dir') + 1]
    Copy-Item -LiteralPath (Join-Path $source $name) -Destination $dir
}
try {
    $env:GITHUB_REPOSITORY = 'example/test'
    $env:PLUGIN_RELEASE_TAG = 'plugin-xueqiu-watch-v1.0.5'
    $env:EXPECTED_COMMIT = 'a' * 40
    $env:GITHUB_STEP_SUMMARY = Join-Path $temp.FullName 'summary.md'
    foreach ($case in 'valid','commit','missing','size','extra') {
        $env:RUNNER_TEMP = Join-Path $temp.FullName $case
        $source = (New-Item -ItemType Directory -Path "$env:RUNNER_TEMP/plugin-release/distribution" -Force).FullName
        $resolvedCommit = if ($case -eq 'commit') { 'b' * 40 } else { $env:EXPECTED_COMMIT }
        $zip = Join-Path $source 'CRS.XueqiuWatch.Desktop-1.0.5-wpf-1.0.15-win-x64.zip'
        [IO.File]::WriteAllBytes($zip, [byte[]](1,2,3))
        if ($case -ne 'missing') {
            $bytes = if ($case -eq 'size') { 4 } else { 3 }
            @{ minimumWorkerVersion = '2.0.13'; packageBytes = $bytes } | ConvertTo-Json | Set-Content "$zip.json"
        }
        $lines = foreach ($file in Get-ChildItem $source -File) {
            '{0}  {1}' -f (Get-FileHash $file.FullName).Hash.ToLowerInvariant(), $file.Name
        }
        $lines | Set-Content "$source/SHA256SUMS.txt"
        $inventory = @(foreach ($file in Get-ChildItem $source -File) {
            @{ name=$file.Name; state='uploaded'; size=$file.Length; digest='sha256:'+(Get-FileHash $file.FullName).Hash.ToLowerInvariant() }
        })
        if ($case -eq 'extra') { $inventory += @{ name = 'extra.txt' } }
        $publication = @{ tag_name=$env:PLUGIN_RELEASE_TAG; draft=$false; prerelease=$false; assets=$inventory } | ConvertTo-Json -Depth 4
        $expectedError = @{commit='prepared commit'; missing='compatibility metadata'; size='packageBytes mismatch'; extra='unexpected or missing assets'}[$case]
        try {
            & $readback
            if ($expectedError) { throw "未拒绝异常发行 $case" }
        } catch {
            if (!$expectedError -or $_.Exception.Message -notmatch $expectedError) { throw }
        }
    }
    Write-Host 'PASS 插件发布回读、标签提交不符、缺少兼容说明、包长度不符和多余资产。'
} finally {
    foreach ($key in $variables) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    $temp.Delete($true)
}
