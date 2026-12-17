param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$Sha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [string]$VersionsDirectory,
    [string]$ProgramsDirectory
)

$ErrorActionPreference = 'Stop'
$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$programs = if ($ProgramsDirectory) { [IO.Path]::GetFullPath($ProgramsDirectory) } else { [Environment]::GetFolderPath('CommonPrograms') }
if (!$programFiles -or !$programs) { throw '系统程序目录或公共开始菜单不可用。' }
$dotnet = Join-Path $programFiles 'dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet) -or !((& $dotnet --list-runtimes) -match '^Microsoft.WindowsDesktop.App 10\.')) {
    throw '请先安装 .NET 10 Desktop Runtime（Windows x64）。'
}

$root = if ($VersionsDirectory) { [IO.Path]::GetFullPath($VersionsDirectory).TrimEnd('\') } else { Join-Path $programFiles 'CRS/Desktop' }
$windows = [Environment]::GetFolderPath('Windows').TrimEnd('\')
if ($windows -and ($root -ieq $windows -or $root.StartsWith($windows + '\', [StringComparison]::OrdinalIgnoreCase))) {
    throw '桌面程序不能安装在 Windows 系统目录内。'
}
$target = Join-Path $root $Version
$stage = Join-Path $root ('.setup-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($root)
$pending = Join-Path $target '.crs-installing'
$pendingIdentity = "$Version/$($Sha256.ToUpperInvariant())"
$createdTarget = $false

function Remove-IncompleteVersion {
    if ([IO.Path]::GetDirectoryName($target) -ine $root -or
        (Get-Item -LiteralPath $target -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw '桌面版本目录不在受控的安装范围内。'
    }
    if (Get-ChildItem -LiteralPath $target -Recurse -Force | Where-Object {
        $_.Attributes -band [IO.FileAttributes]::ReparsePoint
    } | Select-Object -First 1) {
        throw '待整理的版本目录中包含链接。'
    }
    [IO.Directory]::Delete($target, $true)
}

function Get-InstallerDigest([IO.Stream]$Stream) {
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha256.ComputeHash($Stream)).Replace('-', '') }
    finally { $sha256.Dispose() }
}

function Get-InstallerFileDigest([string]$Path) {
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
    try { return Get-InstallerDigest $stream }
    finally { $stream.Dispose() }
}

function Assert-InstalledFiles($Reference) {
    $installed = @(Get-ChildItem -LiteralPath $target -Recurse -File -Force | Where-Object FullName -ine $pending)
    if ($Reference.Count -ne $installed.Count) { throw '本机同版本的文件不同，请使用更新的正式版本。' }
    foreach ($file in $Reference) {
        $existing = Join-Path $target $file.FullName.Substring($stage.Length + 1)
        if (!(Test-Path -LiteralPath $existing -PathType Leaf) -or
            (Get-InstallerFileDigest $existing) -ne (Get-InstallerFileDigest $file.FullName)) {
            throw '本机同版本的文件不同，请使用更新的正式版本。'
        }
    }
}
try {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $input = [IO.File]::Open($Archive, 'Open', 'Read', 'Read')
    try {
        $digest = Get-InstallerDigest $input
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
    if ([IO.File]::Exists($pending)) {
        if ((Get-Item -LiteralPath $pending -Force).Length -gt 128 -or [IO.File]::ReadAllText($pending) -cne $pendingIdentity) {
            throw '发现无法核实的未完成安装记录。'
        }
        Remove-IncompleteVersion
    }
    $reference = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force)
    if ([IO.Directory]::Exists($target)) {
        Assert-InstalledFiles $reference
    } else {
        try {
            [IO.Directory]::Move($stage, $target)
            $createdTarget = $true
        } catch {
            $cause = $_.Exception.GetBaseException()
            if (($cause -isnot [IO.IOException] -and $cause -isnot [UnauthorizedAccessException]) -or
                ![IO.Directory]::Exists($stage) -or [IO.Directory]::Exists($target)) { throw }
            $null = [IO.Directory]::CreateDirectory($target)
            $createdTarget = $true
            [IO.File]::WriteAllText($pending, $pendingIdentity)
            foreach ($file in $reference) {
                $destination = Join-Path $target $file.FullName.Substring($stage.Length + 1)
                $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                [IO.File]::Copy($file.FullName, $destination)
            }
            Assert-InstalledFiles $reference
            [IO.File]::Delete($pending)
        }
    }
    $env:CRS_UPDATE_MODE = 'shortcut'
    $env:CRS_UPDATE_DIRECTORY = $target
    $env:CRS_UPDATE_PROGRAMS = $programs
    & (Join-Path $PSScriptRoot 'Verify-DownloadedDesktopUpdate.ps1')
} catch {
    if ($createdTarget) { Remove-IncompleteVersion }
    throw
} finally {
    if ($stage.StartsWith($root + '\.setup-', [StringComparison]::OrdinalIgnoreCase) -and [IO.Directory]::Exists($stage)) {
        [IO.Directory]::Delete($stage, $true)
    }
}
