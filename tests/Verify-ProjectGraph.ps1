param([string]$RepositoryRoot = (Split-Path -Parent $PSScriptRoot))
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# 从解决方案与项目文件读取实际依赖；不依赖手写的项目数量或允许循环列表。
$root = [IO.Path]::GetFullPath($RepositoryRoot)
$solution = Get-Content -Raw -LiteralPath (Join-Path $root 'CRS.sln')
$graph = @{}
$references = @{}
$executables = @{}
$names = @{}
foreach ($match in [regex]::Matches($solution, '(?m)^Project\("[^"]+"\) = "([^"]+)", "([^"]+\.csproj)"')) {
    $name = $match.Groups[1].Value
    $path = [IO.Path]::GetFullPath((Join-Path $root $match.Groups[2].Value))
    if ($names.ContainsKey($name) -or $graph.ContainsKey($path)) { throw "解决方案项目重复：$name" }
    [xml]$project = Get-Content -Raw -LiteralPath $path
    $names[$name] = $path
    if ($project.SelectSingleNode("//OutputType[.='Exe' or .='WinExe']")) { $executables[$path] = $true }
    # 构建顺序仍参与缺失项目及环路检查，但不算作编译引用。
    $references[$path] = @($project.SelectNodes('//ProjectReference') |
        Where-Object { $_.GetAttribute('ReferenceOutputAssembly') -ne 'false' } |
        ForEach-Object { [IO.Path]::GetFullPath((Join-Path (Split-Path $path -Parent) $_.Include)) })
    $graph[$path] = @($project.SelectNodes('//ProjectReference') | ForEach-Object {
        [IO.Path]::GetFullPath((Join-Path (Split-Path $path -Parent) $_.Include))
    })
}
if ($graph.Count -eq 0) { throw '未读取到解决方案项目。' }
foreach ($path in $graph.Keys) {
    foreach ($dependency in $graph[$path]) {
        if (-not $graph.ContainsKey($dependency)) { throw "引用项目未登记在解决方案：$dependency" }
    }
}
foreach ($productionFile in Get-ChildItem -LiteralPath @((Join-Path $root 'src'), (Join-Path $root 'tests')) -Filter '*.csproj' -Recurse |
    Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]') {
    if (-not $graph.ContainsKey($productionFile.FullName)) { throw "生产或测试项目未登记在解决方案：$($productionFile.Name)" }
}
$states = @{}
function Visit-Project([string]$Path, [string[]]$Stack) {
    if ($states[$Path] -eq 'Visiting') { throw ('项目循环依赖：' + (($Stack + $Path) -join ' -> ')) }
    if ($states[$Path] -eq 'Visited') { return }
    $states[$Path] = 'Visiting'
    foreach ($dependency in $graph[$Path]) { Visit-Project $dependency ($Stack + $Path) }
    $states[$Path] = 'Visited'
}
foreach ($path in $graph.Keys) { Visit-Project $path @() }
$sourceRoot = (Join-Path $root 'src') + [IO.Path]::DirectorySeparatorChar
foreach ($path in $references.Keys) {
    if (!$path.StartsWith($sourceRoot, [StringComparison]::OrdinalIgnoreCase)) { continue }
    foreach ($target in $references[$path]) {
        if (!$target.StartsWith($sourceRoot, [StringComparison]::OrdinalIgnoreCase) -or $executables.ContainsKey($target)) {
            throw "生产项目不得编译引用测试项目或可执行宿主：$path -> $target"
        }
    }
}

# 检查完整引用链，避免通过共享库间接带入服务端、个人保险库或 UI 实现。
function Assert-DependencyTree([string]$Path, [string]$Forbidden, [hashtable]$Seen, [string[]]$Chain) {
    if ($Seen.ContainsKey($Path)) { return }
    $Seen[$Path] = $true
    $name = [IO.Path]::GetFileNameWithoutExtension($Path)
    $next = $Chain + $name
    if ($name -match $Forbidden) { throw ('跨进程依赖越界：' + ($next -join ' -> ')) }
    foreach ($target in $references[$Path]) {
        Assert-DependencyTree $target $Forbidden $Seen $next
    }
}
foreach ($name in $names.Keys) {
    $forbidden = switch -Regex ($name) {
        '^CRS\.(Desktop\.Wpf|AI\.(Client|Models|Transport|Adapters))$' { '^CRS\.AI\.(Gateway|Query|Infrastructure)$' }
        '^CRS\.(Worker\.|AI\.|Plugins\..*\.Jobs$)' { '^CRS\.(Domain|Application|Infrastructure|Security|Desktop\.|Plugin\.Wpf|PluginHost)' }
        '^CRS\.(Installer\.|Desktop\.Installer$|Update\.)' { '^CRS\.(?!Installer\.|Desktop\.Installer$|Update\.)' }
    }
    if ($forbidden) { Assert-DependencyTree $names[$name] ($forbidden -join '|') @{} @() }
}
$document = Get-Content -Raw -LiteralPath (Join-Path $root 'docs/architecture/CURRENT_ARCHITECTURE.md')
$documented = @([regex]::Matches($document, '(?m)^\| (CRS\.[A-Za-z0-9.]+) \|') | ForEach-Object { $_.Groups[1].Value })
if (@($documented | Select-Object -Unique).Count -ne $documented.Count) { throw '当前架构文档项目重复。' }
$difference = @(Compare-Object @($names.Keys | Sort-Object) @($documented | Sort-Object))
if ($difference.Count -ne 0) { throw ('当前架构文档与解决方案项目不一致：' + (($difference | ForEach-Object InputObject) -join ', ')) }
foreach ($row in [regex]::Matches($document, '(?m)^\| (CRS\.[A-Za-z0-9.]+) \| ([^|]+) \|')) {
    $name = $row.Groups[1].Value
    if (-not $names[$name].StartsWith($sourceRoot, [StringComparison]::OrdinalIgnoreCase)) { continue }
    $declared = $row.Groups[2].Value.Trim()
    $expected = @($references[$names[$name]] | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object)
    $actual = @(if ($declared -ne '无') { $declared.Split(',').Trim() | Sort-Object })
    if (($expected -join ',') -ne ($actual -join ',')) { throw "当前架构文档的直接依赖已漂移：$name" }
}
Write-Output "解决方案 $($graph.Count) 个项目清单一致、生产及测试项目完整、无循环依赖。"
