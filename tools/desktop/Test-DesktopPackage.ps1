[CmdletBinding()]
param(
    [string]$DesktopDirectory,
    [string]$ArchivePath,
    [string]$InstallerDirectory,
    [string]$SetupScript,
    [string]$SetupExecutable,
    [string]$ReportPath
)
$ErrorActionPreference = 'Stop'
$forbiddenExtensions = @('.pdb','.mdb','.cache','.tmp','.log','.user','.suo','.pfx','.p12','.key',
    '.bak','.db','.sqlite','.sqlite3','.crsvault','.crsbak','.ps1','.psm1','.psd1','.ps1xml','.psc1','.pssc','.psrc','.bat','.cmd','.sh','.dmp')
$forbiddenNames = @('appsettings.Development.json','secrets.json','development-plugin-outputs.txt',
    'CRS.AI.Gateway.exe','CRS.AI.Gateway.dll','CRS.AI.Gateway.deps.json','CRS.AI.Gateway.runtimeconfig.json',
    'CRS.AI.Query.dll','CRS.AI.Infrastructure.dll')
$records = [Collections.Generic.List[object]]::new()

function Assert-CleanFiles([string]$Root, [string]$Label) {
    $rootPath = [IO.Path]::GetFullPath($Root)
    if (!(Test-Path -LiteralPath $rootPath -PathType Container)) { throw "$Label directory missing: $rootPath" }
    $badDirectories = Get-ChildItem -LiteralPath $rootPath -Force -Directory -Recurse | Where-Object {
        $_.Name -in @('.git','.vs','obj','TestResults','installer-publish') -or $_.Attributes -band [IO.FileAttributes]::ReparsePoint
    }
    if ($badDirectories) { throw "$Label contains build, VCS, temporary or reparse-point directories: $($badDirectories.FullName -join ', ')" }
    $files = @(Get-ChildItem -LiteralPath $rootPath -Force -File -Recurse)
    foreach ($file in $files) {
        if ($file.Extension.ToLowerInvariant() -in $forbiddenExtensions -or $file.Name -in $forbiddenNames -or
            $file.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "$Label contains a forbidden file: $($file.FullName)"
        }
    }
    return $files
}

# 发布目录、便携 ZIP 和 Setup 内的同一 ZIP 都必须只包含宿主。
function Assert-HostPath([string]$Name) {
    if (($Name -match '^Plugins/' -and $Name -cnotin @('Plugins/', 'Plugins/trusted-plugins.json')) -or
        $Name -match '(^|/)(CRS\.Plugins\.|crs\.(national-team|xueqiu-watch|demo)([./-]|$)|plugin\.json$|Microsoft\.Web\.WebView2\.|WebView2Loader\.dll$)' -or
        $Name -match '\.zip$') { throw "Desktop host contains a plugin or nested package: $Name" }
}
function Assert-EmptyIndex([string]$Content) {
    if ($Content -cnotmatch '^\s*\[\s*\]\s*$') { throw 'Desktop host requires an empty trusted plugin index.' }
}

if ($DesktopDirectory) {
    $files = @(Assert-CleanFiles $DesktopDirectory 'Desktop publish')
    $root = [IO.Path]::GetFullPath($DesktopDirectory)
    foreach ($file in $files) { Assert-HostPath ([IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/')) }
    Assert-EmptyIndex ([IO.File]::ReadAllText((Join-Path $root 'Plugins/trusted-plugins.json')))
    if (Test-Path -LiteralPath (Join-Path $root 'WorkerInstaller')) { throw 'Worker installer must not be embedded in the Desktop package.' }
    foreach ($required in @('CRS.Desktop.Wpf.exe','CRS.Desktop.Wpf.dll','CRS.Desktop.Wpf.deps.json',
        'CRS.Desktop.Wpf.runtimeconfig.json','CRS.AI.Transport.dll','Plugins/trusted-plugins.json')) {
        if (!(Test-Path -LiteralPath (Join-Path $root $required) -PathType Leaf)) { throw "Desktop package missing $required" }
    }
    $records.Add([pscustomobject]@{
        Kind='DesktopPublish'; FileCount=$files.Count; Bytes=($files | Measure-Object Length -Sum).Sum
        Sha256=(Get-FileHash -LiteralPath (Join-Path $root 'CRS.Desktop.Wpf.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
    })
}

if ($ArchivePath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $ArchivePath).FullName)
    try {
        if ($archive.Entries.Count -eq 0 -or $archive.Entries.Count -gt 20000) { throw 'Desktop ZIP entry count is invalid.' }
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            Assert-HostPath $name
            if ($name -ceq 'Plugins/trusted-plugins.json') {
                if ($entry.Length -gt 4KB) { throw 'Oversized trusted plugin index.' }
                $reader = [IO.StreamReader]::new($entry.Open())
                try { Assert-EmptyIndex ($reader.ReadToEnd()) } finally { $reader.Dispose() }
            }
            if ($name.Contains('\') -or [IO.Path]::IsPathRooted($name) -or
                ($name.Split('/') | Where-Object { $_ -in @('.','..') -or $_.Contains(':') })) {
                throw "Desktop ZIP contains an unsafe path: $name"
            }
            if (!$names.Add($name)) { throw "Desktop ZIP contains a duplicate path: $name" }
            $extension = [IO.Path]::GetExtension($name).ToLowerInvariant()
            if ($extension -in $forbiddenExtensions -or [IO.Path]::GetFileName($name) -in $forbiddenNames) {
                throw "Desktop ZIP contains a forbidden file: $name"
            }
            if ($entry.Length -gt 512MB) { throw "Desktop ZIP contains an oversized entry: $name" }
        }
        if (!$names.Contains('CRS.Desktop.Wpf.exe') -or !$names.Contains('Plugins/trusted-plugins.json') -or
            !$names.Contains('CRS.AI.Transport.dll')) {
            throw 'Desktop ZIP is missing the WPF entry point, AI transport or trusted plugin index.'
        }
        $records.Add([pscustomobject]@{Kind='DesktopArchive';FileCount=$archive.Entries.Count;Bytes=(Get-Item -LiteralPath $ArchivePath).Length;Sha256=(Get-FileHash -LiteralPath $ArchivePath).Hash.ToLowerInvariant()})
    } finally { $archive.Dispose() }
}

if ($InstallerDirectory) {
    $files = @(Assert-CleanFiles $InstallerDirectory 'Desktop installer publish')
    $exe = Join-Path $InstallerDirectory 'CRS.Desktop.Installer.exe'
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Focused C# desktop installer executable missing.' }
    if ($files.Count -ne 1) { throw "Desktop installer publish should be a single-file payload; found $($files.Count) files." }
    $records.Add([pscustomobject]@{Kind='DesktopInstaller';FileCount=$files.Count;Bytes=($files | Measure-Object Length -Sum).Sum;Sha256=(Get-FileHash -LiteralPath $exe).Hash.ToLowerInvariant()})
}

if ($SetupScript) {
    $iss = Get-Content -LiteralPath $SetupScript -Raw
    $sourceLines = @([regex]::Matches($iss,'(?im)^\s*Source\s*:\s*.*$') | ForEach-Object Value)
    $sourceText = $sourceLines -join [Environment]::NewLine
    if ($sourceLines.Count -ne 2 -or $sourceText -notmatch 'DesktopArchive' -or
        $sourceText -notmatch 'DesktopInstallerExecutable' -or $iss -match '(?i)\.ps1|powershell\.exe|WorkerInstaller') {
        throw 'Inno Setup input must embed exactly the Desktop ZIP and the focused C# installer, with no PowerShell scripts.'
    }
    $records.Add([pscustomobject]@{Kind='InnoSource';FileCount=$sourceLines.Count;Bytes=(Get-Item -LiteralPath $SetupScript).Length;Sha256=(Get-FileHash -LiteralPath $SetupScript).Hash.ToLowerInvariant()})
}

if ($SetupExecutable) {
    $setup = Get-Item -LiteralPath $SetupExecutable
    if ($setup.Length -lt 1MB -or $setup.Length -gt 1GB) { throw 'Final Inno Setup executable size is outside the expected bounds.' }
    $stream = [IO.File]::OpenRead($setup.FullName)
    try {
        if ($stream.ReadByte() -ne 0x4D -or $stream.ReadByte() -ne 0x5A) { throw 'Final setup file is not a Windows PE executable.' }
    } finally { $stream.Dispose() }
    $records.Add([pscustomobject]@{Kind='FinalSetup';FileCount=1;Bytes=$setup.Length;Sha256=(Get-FileHash -LiteralPath $setup.FullName).Hash.ToLowerInvariant()})
}

if ($ReportPath) {
    $report = [pscustomobject]@{GeneratedUtc=[DateTimeOffset]::UtcNow;Checks=$records}
    $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ReportPath -Encoding utf8
}
$records | ForEach-Object { Write-Output ("PASS {0}: {1} files, {2} bytes, SHA256 {3}" -f $_.Kind,$_.FileCount,$_.Bytes,$_.Sha256) }
