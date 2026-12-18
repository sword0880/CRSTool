#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$Unsigned
)
$ErrorActionPreference = 'Stop'
if (!$Unsigned -and ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted')) {
    throw '桌面签名须在 GitHub 托管的临时 Windows 构建机运行。'
}
$package = (Get-Item -LiteralPath $PackageDirectory).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory)
$boundary = $package.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if ((Test-Path -LiteralPath $output) -or $output.StartsWith($boundary, [StringComparison]::OrdinalIgnoreCase)) {
    throw '发行输出须为打包目录之外的全新目录。'
}

$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$project = [xml](Get-Content -LiteralPath (Join-Path $repository 'src/Desktop/CRS.Desktop.Wpf/CRS.Desktop.Wpf.csproj') -Raw)
$version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$desktop = Join-Path $package 'CRS.Desktop.Wpf.exe'
$assembly = Join-Path $package 'CRS.Desktop.Wpf.dll'
if (!(Test-Path -LiteralPath $desktop -PathType Leaf)) { throw '桌面包缺少应用入口。' }
$builtVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion.Split('+')[0]
if ($version -cnotmatch '^\d+\.\d+\.\d+$' -or $version -cne $builtVersion) {
    throw '桌面实际构建版本与发行版本不一致。'
}
$pluginRoot = Join-Path $package 'Plugins'
$pluginIndex = Join-Path $pluginRoot 'trusted-plugins.json'
if (!(Test-Path -LiteralPath $pluginIndex -PathType Leaf)) {
    throw '桌面包缺少预装插件清单。请使用 tests/Publish-Plugins.ps1 -DesktopOnly 生成完整桌面包。'
}
$plugins = @(Get-Content -LiteralPath $pluginIndex -Raw | ConvertFrom-Json)
foreach ($id in @('crs.national-team', 'crs.xueqiu-watch')) {
    $directoryPattern = '^' + [regex]::Escape($id) + '/\d+\.\d+\.\d+$'
    $entries = @($plugins | Where-Object { $_.Directory -cmatch $directoryPattern })
    if ($entries.Count -ne 1 -or !(Test-Path -LiteralPath (Join-Path $pluginRoot "$($entries[0].Directory)/plugin.json") -PathType Leaf)) {
        throw "桌面包缺少 $id 预装插件。"
    }
}
$packageFiles = Get-ChildItem -LiteralPath $package -Recurse -Force -File
if ($packageFiles | Where-Object {
    $_.Name -match '\.(?:pfx|p12|key|db|sqlite3?|bak|log|crsvault|crsbak|Jobs\.dll)

function Write-DesktopArchive {
    $null = New-Item -ItemType Directory -Path $output
    $archiveName = "CRS.Desktop.Wpf-$version-win-x64.zip"
    $archive = Join-Path $output $archiveName
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
    $digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksums = Join-Path $output 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($checksums, "$digest  $archiveName`n", [Text.Encoding]::ASCII)
    Write-Host "Desktop archive SHA-256: $digest"
    $audit = Join-Path $output 'DesktopPackageAudit.json'
    & (Join-Path $PSScriptRoot 'Test-DesktopPackage.ps1') -ArchivePath $archive -ReportPath $audit
    $auditHash = (Get-FileHash -LiteralPath $audit -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::AppendAllText($checksums, "$auditHash  DesktopPackageAudit.json" + [Environment]::NewLine, [Text.Encoding]::ASCII)
    return $checksums
}

if ($Unsigned) {
    if ((Get-AuthenticodeSignature -LiteralPath $desktop).Status -ne 'NotSigned') {
        throw '无签名发行要求桌面应用入口未签名。'
    }
    $null = Write-DesktopArchive
    return
}

$signTool = Get-ChildItem -Path "${env:ProgramFiles(x86)}/Windows Kits/10/bin/10.*/x64/signtool.exe" -File |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (!$signTool) { throw '需要 Windows SDK x64 SignTool。' }
if ($env:EXPECTED_PUBLISHER -notmatch '^[0-9a-f]{64}$' -or !$env:TRUSTED_CA_PEM -or !$env:WORKER_RELEASE_PFX_BASE64) {
    throw '发行环境需要内部签名证书、独立配置的发布者指纹与信任链。'
}

$key = [Convert]::FromBase64String($env:WORKER_RELEASE_PFX_BASE64)
$password = $env:WORKER_RELEASE_PFX_PASSWORD
Remove-Item Env:WORKER_RELEASE_PFX_BASE64, Env:WORKER_RELEASE_PFX_PASSWORD -ErrorAction SilentlyContinue
try {
    $certificate = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12(
        $key, $password,
        [Security.Cryptography.X509Certificates.X509KeyStorageFlags]'UserKeySet, PersistKeySet')
} finally {
    [Array]::Clear($key)
    $password = $null
}

$ca = [Security.Cryptography.X509Certificates.X509Certificate2Collection]::new()
$chain = [Security.Cryptography.X509Certificates.X509Chain]::new()
$personalStore = [Security.Cryptography.X509Certificates.X509Store]::new('My', 'CurrentUser')
# The user root store can show a confirmation dialog on a headless runner.
$rootStore = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$addedLeaf = $false
$addedRoot = $false
try {
    $actual = [Convert]::ToHexString($certificate.GetCertHash([Security.Cryptography.HashAlgorithmName]::SHA256))
    if (!$certificate.HasPrivateKey -or $actual -ne $env:EXPECTED_PUBLISHER) {
        throw '桌面签名证书与受信发布者指纹不一致。'
    }
    $ca.ImportFromPem($env:TRUSTED_CA_PEM)
    $chain.ChainPolicy.TrustMode = 'CustomRootTrust'
    $chain.ChainPolicy.CustomTrustStore.AddRange($ca)
    $chain.ChainPolicy.ExtraStore.AddRange($ca)
    $chain.ChainPolicy.RevocationMode = 'NoCheck'
    $null = $chain.ChainPolicy.ApplicationPolicy.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
    if (!$chain.Build($certificate)) { throw '内部发布者证书的代码签名链验证失败。' }
    Write-Output 'Verified the pinned signing certificate and its private trust chain.'
    $root = $chain.ChainElements[$chain.ChainElements.Count - 1].Certificate
    $rootStore.Open('ReadWrite')
    if ($rootStore.Certificates.Thumbprint -notcontains $root.Thumbprint) {
        $rootStore.Add($root)
        $addedRoot = $true
    }
    $personalStore.Open('ReadWrite')
    if ($personalStore.Certificates.Thumbprint -contains $certificate.Thumbprint) {
        throw '签名环境中已有同指纹的个人证书。'
    }
    $personalStore.Add($certificate)
    $addedLeaf = $true

    Write-Output 'Signing the desktop executable with Windows SignTool.'
    & $signTool.FullName sign /s My /sha1 $certificate.Thumbprint /fd SHA256 $desktop
    if ($LASTEXITCODE -ne 0) { throw '桌面 Authenticode 签名失败。' }
    & $signTool.FullName verify /pa $desktop
    $authenticode = Get-AuthenticodeSignature -LiteralPath $desktop
    if ($LASTEXITCODE -ne 0 -or $authenticode.Status -ne 'Valid' -or
        $authenticode.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
        throw '桌面可执行文件签名复验失败。'
    }

    $checksums = Write-DesktopArchive
    Add-Type -AssemblyName System.Security.Cryptography.Pkcs
    $checksumContent = [Security.Cryptography.Pkcs.ContentInfo]::new([IO.File]::ReadAllBytes($checksums))
    $cms = [Security.Cryptography.Pkcs.SignedCms]::new($checksumContent, $true)
    $signer = [Security.Cryptography.Pkcs.CmsSigner]::new($certificate)
    $signer.IncludeOption = 'EndCertOnly'
    $signer.DigestAlgorithm = [Security.Cryptography.Oid]::new('2.16.840.1.101.3.4.2.1')
    $cms.ComputeSignature($signer, $true)
    $signature = $cms.Encode()
    $verified = [Security.Cryptography.Pkcs.SignedCms]::new($checksumContent, $true)
    $verified.Decode($signature)
    # Validate the CMS bytes here. The private CA chain and SHA-256 pin were
    # verified above because this internal CA does not provide a CRL endpoint.
    $verified.CheckSignature($true)
    if ($verified.SignerInfos.Count -ne 1 -or
        [Convert]::ToHexString($verified.SignerInfos[0].Certificate.GetCertHash([Security.Cryptography.HashAlgorithmName]::SHA256)) -ne $actual) {
        throw '桌面发行清单签名复验失败。'
    }
    [IO.File]::WriteAllBytes((Join-Path $output 'SHA256SUMS.txt.p7s'), $signature)
    Write-Output 'Verified the detached signature of the desktop archive checksum.'
} finally {
    if ($addedLeaf) { $personalStore.Remove($certificate) }
    if ($addedRoot) { $rootStore.Remove($root) }
    $personalStore.Dispose()
    $rootStore.Dispose()
    $chain.Dispose()
    foreach ($trusted in $ca) { $trusted.Dispose() }
    $certificate.Dispose()
}
 -or
    $_.Name -eq 'settings.json' -or $_.Attributes -band [IO.FileAttributes]::ReparsePoint
}) {
    throw '桌面包中发现后台入口、敏感文件或重解析点。'
}
& (Join-Path $PSScriptRoot 'Test-DesktopPackage.ps1') -DesktopDirectory $package

function Write-DesktopArchive {
    $null = New-Item -ItemType Directory -Path $output
    $archiveName = "CRS.Desktop.Wpf-$version-win-x64.zip"
    $archive = Join-Path $output $archiveName
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
    $digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksums = Join-Path $output 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($checksums, "$digest  $archiveName`n", [Text.Encoding]::ASCII)
    Write-Host "Desktop archive SHA-256: $digest"
    return $checksums
}

if ($Unsigned) {
    if ((Get-AuthenticodeSignature -LiteralPath $desktop).Status -ne 'NotSigned') {
        throw '无签名发行要求桌面应用入口未签名。'
    }
    $null = Write-DesktopArchive
    return
}

$signTool = Get-ChildItem -Path "${env:ProgramFiles(x86)}/Windows Kits/10/bin/10.*/x64/signtool.exe" -File |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (!$signTool) { throw '需要 Windows SDK x64 SignTool。' }
if ($env:EXPECTED_PUBLISHER -notmatch '^[0-9a-f]{64}$' -or !$env:TRUSTED_CA_PEM -or !$env:WORKER_RELEASE_PFX_BASE64) {
    throw '发行环境需要内部签名证书、独立配置的发布者指纹与信任链。'
}

$key = [Convert]::FromBase64String($env:WORKER_RELEASE_PFX_BASE64)
$password = $env:WORKER_RELEASE_PFX_PASSWORD
Remove-Item Env:WORKER_RELEASE_PFX_BASE64, Env:WORKER_RELEASE_PFX_PASSWORD -ErrorAction SilentlyContinue
try {
    $certificate = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12(
        $key, $password,
        [Security.Cryptography.X509Certificates.X509KeyStorageFlags]'UserKeySet, PersistKeySet')
} finally {
    [Array]::Clear($key)
    $password = $null
}

$ca = [Security.Cryptography.X509Certificates.X509Certificate2Collection]::new()
$chain = [Security.Cryptography.X509Certificates.X509Chain]::new()
$personalStore = [Security.Cryptography.X509Certificates.X509Store]::new('My', 'CurrentUser')
# The user root store can show a confirmation dialog on a headless runner.
$rootStore = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$addedLeaf = $false
$addedRoot = $false
try {
    $actual = [Convert]::ToHexString($certificate.GetCertHash([Security.Cryptography.HashAlgorithmName]::SHA256))
    if (!$certificate.HasPrivateKey -or $actual -ne $env:EXPECTED_PUBLISHER) {
        throw '桌面签名证书与受信发布者指纹不一致。'
    }
    $ca.ImportFromPem($env:TRUSTED_CA_PEM)
    $chain.ChainPolicy.TrustMode = 'CustomRootTrust'
    $chain.ChainPolicy.CustomTrustStore.AddRange($ca)
    $chain.ChainPolicy.ExtraStore.AddRange($ca)
    $chain.ChainPolicy.RevocationMode = 'NoCheck'
    $null = $chain.ChainPolicy.ApplicationPolicy.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
    if (!$chain.Build($certificate)) { throw '内部发布者证书的代码签名链验证失败。' }
    Write-Output 'Verified the pinned signing certificate and its private trust chain.'
    $root = $chain.ChainElements[$chain.ChainElements.Count - 1].Certificate
    $rootStore.Open('ReadWrite')
    if ($rootStore.Certificates.Thumbprint -notcontains $root.Thumbprint) {
        $rootStore.Add($root)
        $addedRoot = $true
    }
    $personalStore.Open('ReadWrite')
    if ($personalStore.Certificates.Thumbprint -contains $certificate.Thumbprint) {
        throw '签名环境中已有同指纹的个人证书。'
    }
    $personalStore.Add($certificate)
    $addedLeaf = $true

    Write-Output 'Signing the desktop executable with Windows SignTool.'
    & $signTool.FullName sign /s My /sha1 $certificate.Thumbprint /fd SHA256 $desktop
    if ($LASTEXITCODE -ne 0) { throw '桌面 Authenticode 签名失败。' }
    & $signTool.FullName verify /pa $desktop
    $authenticode = Get-AuthenticodeSignature -LiteralPath $desktop
    if ($LASTEXITCODE -ne 0 -or $authenticode.Status -ne 'Valid' -or
        $authenticode.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
        throw '桌面可执行文件签名复验失败。'
    }

    $checksums = Write-DesktopArchive
    Add-Type -AssemblyName System.Security.Cryptography.Pkcs
    $checksumContent = [Security.Cryptography.Pkcs.ContentInfo]::new([IO.File]::ReadAllBytes($checksums))
    $cms = [Security.Cryptography.Pkcs.SignedCms]::new($checksumContent, $true)
    $signer = [Security.Cryptography.Pkcs.CmsSigner]::new($certificate)
    $signer.IncludeOption = 'EndCertOnly'
    $signer.DigestAlgorithm = [Security.Cryptography.Oid]::new('2.16.840.1.101.3.4.2.1')
    $cms.ComputeSignature($signer, $true)
    $signature = $cms.Encode()
    $verified = [Security.Cryptography.Pkcs.SignedCms]::new($checksumContent, $true)
    $verified.Decode($signature)
    # Validate the CMS bytes here. The private CA chain and SHA-256 pin were
    # verified above because this internal CA does not provide a CRL endpoint.
    $verified.CheckSignature($true)
    if ($verified.SignerInfos.Count -ne 1 -or
        [Convert]::ToHexString($verified.SignerInfos[0].Certificate.GetCertHash([Security.Cryptography.HashAlgorithmName]::SHA256)) -ne $actual) {
        throw '桌面发行清单签名复验失败。'
    }
    [IO.File]::WriteAllBytes((Join-Path $output 'SHA256SUMS.txt.p7s'), $signature)
    Write-Output 'Verified the detached signature of the desktop archive checksum.'
} finally {
    if ($addedLeaf) { $personalStore.Remove($certificate) }
    if ($addedRoot) { $rootStore.Remove($root) }
    $personalStore.Dispose()
    $rootStore.Dispose()
    $chain.Dispose()
    foreach ($trusted in $ca) { $trusted.Dispose() }
    $certificate.Dispose()
}
