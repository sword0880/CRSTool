param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$Sha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [string]$VersionsDirectory,
    [string]$ProgramsDirectory
)

$ErrorActionPreference = 'Stop'
$local = [Environment]::GetFolderPath('LocalApplicationData')
$programs = if ($ProgramsDirectory) { [IO.Path]::GetFullPath($ProgramsDirectory) } else { [Environment]::GetFolderPath('Programs') }
if (!$local -or !$programs) { throw '当前账户的应用目录或开始菜单不可用。' }
$dotnet = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet) -or !((& $dotnet --list-runtimes) -match '^Microsoft.WindowsDesktop.App 10\.')) {
    throw '请先安装 .NET 10 Desktop Runtime（Windows x64）。'
}

$root = if ($VersionsDirectory) { [IO.Path]::GetFullPath($VersionsDirectory).TrimEnd('\') } else { Join-Path $local 'CRSTool/DesktopVersions' }
$target = Join-Path $root $Version
$stage = Join-Path $root ('.setup-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($root)
$moved = $false
try {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $input = [IO.File]::Open($Archive, 'Open', 'Read', 'Read')
    try {
        $hash = [Security.Cryptography.SHA256]::Create()
        try { $digest = [BitConverter]::ToString($hash.ComputeHash($input)).Replace('-', '') }
        finally { $hash.Dispose() }
        if ($digest -ne $Sha256) { throw '桌面安装包 SHA-256 校验失败。' }
        $input.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($input, 'Read', $true)
        try { [IO.Compression.ZipFileExtensions]::ExtractToDirectory($zip, $stage) }
        finally { $zip.Dispose() }
    } finally { $input.Dispose() }

    $assembly = Join-Path $stage 'CRS.Desktop.Wpf.dll'
    if (!(Test-Path -LiteralPath (Join-Path $stage 'CRS.Desktop.Wpf.exe') -PathType Leaf) -or
        [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion.Split('+')[0] -cne $Version) {
        throw '安装包缺少应用入口，或版本与发行记录不一致。'
    }
    if ([IO.Directory]::Exists($target)) {
        $reference = @(Get-ChildItem -LiteralPath $stage -Recurse -File)
        $installed = @(Get-ChildItem -LiteralPath $target -Recurse -File)
        if ($reference.Count -ne $installed.Count) { throw '本机同版本的文件不同，请使用更新的正式版本。' }
        foreach ($file in $reference) {
            $existing = Join-Path $target $file.FullName.Substring($stage.Length + 1)
            if (!(Test-Path -LiteralPath $existing -PathType Leaf) -or
                (Get-FileHash -LiteralPath $existing).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                throw '本机同版本的文件不同，请使用更新的正式版本。'
            }
        }
    } else {
        [IO.Directory]::Move($stage, $target)
        $moved = $true
    }
    $env:CRS_UPDATE_MODE = 'shortcut'
    $env:CRS_UPDATE_DIRECTORY = $target
    $env:CRS_UPDATE_PROGRAMS = $programs
    & (Join-Path $PSScriptRoot 'Verify-DownloadedDesktopUpdate.ps1')
} catch {
    if ($moved) { [IO.Directory]::Move($target, $stage) }
    throw
} finally {
    if ($stage.StartsWith($root + '\.setup-', [StringComparison]::OrdinalIgnoreCase) -and [IO.Directory]::Exists($stage)) {
        [IO.Directory]::Delete($stage, $true)
    }
}
