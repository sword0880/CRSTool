# 检查受版本控制和新建的 Markdown。外部链接不联网，保留历史快照指向。
[CmdletBinding()]
param([switch]$Inventory)
$ErrorActionPreference='Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$files = @(git -C $root -c core.quotepath=false ls-files --cached --others --exclude-standard -- '*.md' |
    Where-Object { [IO.File]::Exists((Join-Path $root $_)) })
if ($LASTEXITCODE -or !$files.Count) { throw '未找到 Markdown 文件。' }
$documents = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
$links = [Collections.Generic.List[object]]::new()
$errors = [Collections.Generic.List[string]]::new()
foreach ($file in $files) {
    $anchors = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $documents[$file] = @{ Anchors=$anchors; Incoming=0; Outgoing=0 }
    $content = [IO.File]::ReadAllText((Join-Path $root $file), [Text.UTF8Encoding]::new($false,$true))
    if ($file -eq 'README.md' -and $content -match '(?i)(?:desktop-v|worker-v|plugin-(?:national-team|xueqiu-watch)-v|CRS\.Desktop\.Wpf-)\d+\.\d+\.\d+') {
        $errors.Add('项目首页应链接发行入口，避免固定补丁版本。')
    }
    if ([string]::IsNullOrWhiteSpace($content)) { $errors.Add("空文件 $file") }
    $fence = ''; $number=0
    foreach ($line in $content -split "\r?\n") {
        $number++
        if ($line -match '^\s*(`{3,}|~{3,})') {
            if (!$fence) { $fence=$Matches[1] } elseif ($Matches[1].StartsWith($fence)) { $fence='' }
            continue
        }
        if ($fence) { continue }
        if ($line -match '^ {0,3}#{1,6}\s+(.+)$') {
            $title=$Matches[1].Trim() -replace '\[([^\]]+)\]\([^)]+\)','$1'
            $slug=($title.ToLowerInvariant() -replace '[^\p{L}\p{M}\p{N}_\- ]','') -replace ' ','-'
            $suffix=0
            $baseSlug = $slug
            while (!$anchors.Add($slug)) {
                $suffix++
                $slug="$baseSlug-$suffix"
            }
        }
        $prose = $line -replace '`[^`]*`',''
        foreach ($m in [regex]::Matches($prose, '<a\s+(?:id|name)="([^"]+)"')) { [void]$anchors.Add($m.Groups[1].Value) }
        foreach ($m in [regex]::Matches($prose, '(?:\]\(\s*|^\s*\[[^\]]+\]:\s*)(?:<([^>]+)>|([^\s)]+))')) {
            $target = $m.Groups[1].Value + $m.Groups[2].Value
            if ($target -match '^([a-z][\w+.-]*:|//)') { continue }
            $parts = $target -split '#',2
            $relative = [Uri]::UnescapeDataString(($parts[0] -split '\?')[0])
            $base = [IO.Path]::GetDirectoryName((Join-Path $root $file))
            $path = if (!$relative) { Join-Path $root $file } elseif ($relative.StartsWith('/')) {
                Join-Path $root $relative.TrimStart('/')
            } else { Join-Path $base $relative }
            $key=[IO.Path]::GetRelativePath($root,$path).Replace('\','/')
            $links.Add(@{From=$file;Line=$number;To=$key;Anchor=[Uri]::UnescapeDataString([string]$parts[1])})
        }
    }
    if ($fence) { $errors.Add("代码块未关闭 $file") }
}
foreach ($link in $links) {
    $to=$link.To
    $source="$($link.From):$($link.Line)"
    if ($to.StartsWith('../') -or ($to.EndsWith('.md') -and !$documents.ContainsKey($to)) -or
        !(Test-Path -LiteralPath (Join-Path $root $to))) { $errors.Add("$source -> $to"); continue }
    if ($documents.ContainsKey($to)) {
        if ($link.From -ne $to) { $documents[$to].Incoming++; $documents[$link.From].Outgoing++ }
        if ($link.Anchor -and !$documents[$to].Anchors.Contains($link.Anchor)) { $errors.Add("$source -> $to#$($link.Anchor)") }
    }
}
if ($Inventory) {
    foreach ($file in $files) {
        [pscustomobject]@{File=$file; Incoming=$documents[$file].Incoming; Outgoing=$documents[$file].Outgoing}
    }
}
if ($errors.Count) { $errors | ForEach-Object { Write-Warning $_ }; throw "$($errors.Count) 处 Markdown 错误。" }
Write-Host "PASS $($files.Count) 份 Markdown，$($links.Count) 处本地引用，$(@($links | Where-Object Anchor).Count) 个锚点引用。"
