#Requires -Version 7.4
$ErrorActionPreference = 'Stop'

function Test-CrsOtherRuntime([string]$Name) {
    # 通用 win/lib 可能包含 ServiceController 等托管依赖。
    return $Name -match '(?:^|/)runtimes/(?!win-x64/|win/lib/)[^/]+/'
}

function Assert-CrsWindowsAsset([string]$Name, [IO.Stream]$Stream) {
    if ((Test-CrsOtherRuntime $Name) -or $Name -match '\.(pdb|a|dylib|so(?:\.[^/]+)?)$') {
        throw "Windows x64 包中出现非目标运行时或符号：$Name"
    }
    $magic = [byte[]]::new(4)
    if ($Stream.ReadAtLeast($magic,4,$false) -lt 4) { return }
    if ([Convert]::ToHexString($magic) -in @('7F454C46','CFFAEDFE','FEEDFACF','CEFAEDFE','FEEDFACE','CAFEBABE')) {
        throw "Windows 包中发现 ELF 或 Mach-O：$Name"
    }
    if ($magic[0] -ne 77 -or $magic[1] -ne 90 -or !$Stream.CanSeek) { return }
    $Stream.Position=0
    $pe=[Reflection.PortableExecutable.PEReader]::new($Stream,[Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
    try {
        $headers=$pe.PEHeaders
        if ($headers.CoffHeader.Machine -eq [Reflection.PortableExecutable.Machine]::Amd64) { return }
        if ($headers.CoffHeader.Machine -eq [Reflection.PortableExecutable.Machine]::I386 -and $pe.HasMetadata -and
            ($headers.CorHeader.Flags -band 1) -and !($headers.CorHeader.Flags -band 2)) { return }
        throw "文件不能在 Windows x64 宿主中加载：$Name"
    } finally { $pe.Dispose() }
}

function Assert-CrsWindowsPayload([string]$Directory, [string]$Role, [long]$BaselineBytes=0) {
    $root=[IO.Path]::GetFullPath($Directory)
    $size=0L
    $count=0
    foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "发布目录含链接：$item" }
        if ($item.PSIsContainer) { continue }
        $name=[IO.Path]::GetRelativePath($root,$item.FullName).Replace('\','/')
        if ($Role -in 'worker-full','worker-release','national-team-worker','xueqiu-worker','equity-research-worker' -and
            $item.Name -match '^(CRS\.Plugin\.Wpf|CRS\.Plugins\.NationalTeamWatch|CRS\.Plugins\.XueqiuWatch\.Wpf|CRS\.Plugins\.EquityResearch\.Wpf|Wpf\.Ui|LiveChartsCore\.SkiaSharpView\.WPF|PresentationFramework)\.dll$') {
            throw "Worker 发行包中含桌面组件：$name"
        }
        $stream=$item.OpenRead()
        try { Assert-CrsWindowsAsset $name $stream } finally { $stream.Dispose() }
        $size+=$item.Length
        $count++
    }
    if (!$count) { throw "空发布目录：$Role" }
    Write-Host "$Role win-x64 files=$count bytes=$size"
    if ($BaselineBytes -gt 0) {
        $growth=$size-$BaselineBytes
        if ($growth -gt 10MB -and $growth -gt $BaselineBytes*0.15) { throw "超出 $Role 体积基线，请检查新增依赖并复核基线。" }
        if ($growth -gt 10MB -or $growth -gt $BaselineBytes*0.05) { Write-Warning "$Role 发布体积增加 $growth 字节" }
    }
}

function Assert-CrsWindowsArchive([string]$Archive) {
    $zip=[IO.Compression.ZipFile]::OpenRead([IO.Path]::GetFullPath($Archive))
    try {
        foreach ($entry in $zip.Entries) {
            if (!$entry.Name) { continue }
            $stream=$entry.Open()
            try { Assert-CrsWindowsAsset ($entry.FullName.Replace('\','/')) $stream } finally { $stream.Dispose() }
        }
        Write-Host "win-x64 archive=$([IO.Path]::GetFileName($Archive)) bytes=$((Get-Item -LiteralPath $Archive).Length)"
    } finally { $zip.Dispose() }
}

# 只用于新建的临时发布输出，在生成任何索引前调用。永不操作正式安装目录。
function Select-CrsWindowsPayload([string]$Directory, [string]$Role, [string]$SymbolRoot) {
    $root=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Directory))
    $symbols=[IO.Path]::GetFullPath($SymbolRoot)
    if ($Role -notmatch '^[a-zA-Z0-9_-][a-zA-Z0-9_.-]*$' -or !$IsWindows -or
        $root.StartsWith($env:ProgramFiles,[StringComparison]::OrdinalIgnoreCase) -or
        $symbols.StartsWith($root+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or
        $symbols -eq $root) { throw '发布输出或符号目录不安全。' }
    foreach ($path in @($root,$symbols)) {
        for ($dir=[IO.DirectoryInfo]::new($path); $null -ne $dir; $dir=$dir.Parent) {
            if ($dir.Exists -and $dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "发布路径含链接：$dir" }
        }
    }
    $entries=@(Get-ChildItem -LiteralPath $root -Recurse -Force)
    if ($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) { throw '发布目录中存在链接。' }
    $index=@()
    $archive=Join-Path $symbols "$Role-$([Guid]::NewGuid().ToString('N'))"
    foreach ($file in $entries) {
        if ($file.PSIsContainer) { continue }
        $relative=[IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
        if (Test-CrsOtherRuntime $relative) { Remove-Item -LiteralPath $file.FullName -Force; continue }
        if ($file.Extension -ne '.pdb') { continue }
        $target=Join-Path $archive $relative
        $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        $dll=[IO.Path]::ChangeExtension($file.FullName,'.dll')
        $index+=@{path=$relative;sha256=(Get-FileHash -LiteralPath $file.FullName).Hash
            binary=if(Test-Path -LiteralPath $dll){(Get-FileHash -LiteralPath $dll).Hash}
            version=if(Test-Path -LiteralPath $dll){[Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion} }
        Copy-Item -LiteralPath $file.FullName -Destination $target
        Remove-Item -LiteralPath $file.FullName
    }
    if ($index) {
        @{rid='win-x64';role=$Role;commit=$env:GITHUB_SHA;files=$index} | ConvertTo-Json -Depth 6 |
            Set-Content -LiteralPath (Join-Path $archive 'symbols.json') -Encoding utf8NoBOM
    }
    foreach ($dir in $entries | Where-Object PSIsContainer | Sort-Object { $_.FullName.Length } -Descending) {
        if (![IO.Directory]::EnumerateFileSystemEntries($dir.FullName).GetEnumerator().MoveNext()) { [IO.Directory]::Delete($dir.FullName) }
    }
    Assert-CrsWindowsPayload $root $Role
}

Export-ModuleMember -Function Select-CrsWindowsPayload,Assert-CrsWindowsPayload,Assert-CrsWindowsArchive
