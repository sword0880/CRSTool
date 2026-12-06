#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$ArchiveSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$ManifestSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Commit,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [Parameter(Mandatory)][Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference='Stop'

$now=[DateTime]::Now
$codeSigning=@($Certificate.Extensions |
    Where-Object {$_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]} |
    ForEach-Object {$_.EnhancedKeyUsages} | Where-Object Value -eq '1.3.6.1.5.5.7.3.3')
if(!$Certificate.HasPrivateKey -or $now -lt $Certificate.NotBefore -or $now -gt $Certificate.NotAfter -or !$codeSigning.Count){
    throw '需要带私钥且有效的代码签名证书。'
}
$actual=(Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash.ToLowerInvariant()
if($actual -ne $ArchiveSha256){throw 'Linux 候选压缩包与验收作业输出的指纹不一致。'}
$output=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path -LiteralPath $output){throw 'Linux 签名产物需要新的输出目录。'}
$null=New-Item -Path $output -ItemType Directory

# 签名元数据绑定源码、版本、压缩包与内部清单。发布者指纹由目标机独立配置。
$receipt=([string[]]@('format=crs-linux-candidate-1','platform=linux-x64',"version=$Version","commit=$($Commit.ToLowerInvariant())",
    "archive_sha256=$actual","manifest_sha256=$($ManifestSha256.ToLowerInvariant())") -join "`n")+"`n"
$bytes=[Text.Encoding]::ASCII.GetBytes($receipt)
Add-Type -AssemblyName System.Security.Cryptography.Pkcs
$content=[Security.Cryptography.Pkcs.ContentInfo]::new($bytes)
$cms=[Security.Cryptography.Pkcs.SignedCms]::new($content,$true)
$signer=[Security.Cryptography.Pkcs.CmsSigner]::new($Certificate)
$signer.IncludeOption=[Security.Cryptography.X509Certificates.X509IncludeOption]::ExcludeRoot
$signer.DigestAlgorithm=[Security.Cryptography.Oid]::new('2.16.840.1.101.3.4.2.1')
$cms.ComputeSignature($signer,$true)
$cms.CheckSignature($true)
$copy=Join-Path $output 'crs-worker-trial-linux-x64.tar.gz'
[IO.File]::Copy((Get-Item -LiteralPath $Archive).FullName,$copy)
if((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $actual){throw '将候选包复制到签名输出目录时内容发生变化。'}
[IO.File]::WriteAllBytes((Join-Path $output 'linux-candidate.txt'),$bytes)
[IO.File]::WriteAllBytes((Join-Path $output 'linux-candidate.txt.p7s'),$cms.Encode())
[Convert]::ToHexString($Certificate.GetCertHash([Security.Cryptography.HashAlgorithmName]::SHA256))
