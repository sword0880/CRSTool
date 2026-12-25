#Requires -Version 7.4
[CmdletBinding(DefaultParameterSetName='Range')]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$ExpectedVersion,
    [Parameter(Mandatory,ParameterSetName='Legacy')][string[]]$UpgradeFromVersions,
    [Parameter(Mandatory,ParameterSetName='Range')][string]$MinimumUpgradeFromVersion,
    [Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(1,100)][int]$DesktopProtocol=2
)
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'WorkerMaintenance.psm1') -Force
$source=[IO.Path]::GetFullPath($PackageDirectory)
$outputRoot=[IO.Path]::GetFullPath($OutputDirectory)
Assert-WorkerNoLinks $outputRoot
if($outputRoot -eq $source -or $outputRoot.StartsWith($source+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){
    throw '输出目录必须位于发布包之外。'
}
$release=Test-WorkerPackage $source -Development
Assert-WorkerNoDeploymentScripts $source
if(Test-Path -LiteralPath (Get-WorkerChild $source 'release.json.p7s')){
    throw '请使用未经签名的构建目录创建新发行。'
}
if ($PSCmdlet.ParameterSetName -eq 'Range') {
    & (Join-Path $PSScriptRoot 'Test-WorkerReleaseVersions.ps1') -ExpectedVersion $ExpectedVersion `
        -ActualVersion $release.version -MinimumUpgradeFromVersion $MinimumUpgradeFromVersion
    $target = [version]$ExpectedVersion
    $minimum = [version]$MinimumUpgradeFromVersion
    # Retain a generated equivalent list for existing maintenance/verification tools.
    $UpgradeFromVersions = @(for ($patch = $minimum.Build; $patch -lt $target.Build; $patch++) {
        "$($target.Major).$($target.Minor).$patch"
    })
} else {
    & (Join-Path $PSScriptRoot 'Test-WorkerReleaseVersions.ps1') -ExpectedVersion $ExpectedVersion `
        -ActualVersion $release.version -UpgradeFromVersions $UpgradeFromVersions
}
if($Certificate){
    $codeSigning=@($Certificate.Extensions |
        Where-Object {$_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]} |
        ForEach-Object {$_.EnhancedKeyUsages} | Where-Object {$_.Value -eq '1.3.6.1.5.5.7.3.3'})
    if(-not $Certificate.HasPrivateKey -or [DateTime]::Now -lt $Certificate.NotBefore -or [DateTime]::Now -gt $Certificate.NotAfter -or
        $codeSigning.Count -eq 0){
        throw '需要带私钥且有效的代码签名证书。'
    }
    Add-Type -AssemblyName System.Security.Cryptography.Pkcs
}
$null=[IO.Directory]::CreateDirectory($outputRoot)
$assetName=if($Certificate){'CRS.Worker.Service-win-x64.zip'}else{'CRS.Worker.Service-win-x64-unsigned.zip'}
$zip=Get-WorkerChild $outputRoot $assetName
if(Test-Path -LiteralPath $zip){throw '正式安装包输出已存在。'}
$stage=Get-WorkerChild $outputRoot ('signing-'+[Guid]::NewGuid().ToString('N'))
$tempZip=$stage+'.zip'
try {
    Copy-Item -LiteralPath $source -Destination $stage -Recurse
    $release.development=$false
    $release.desktopProtocol=$DesktopProtocol
    $release.upgradeFromVersions=@($UpgradeFromVersions | Sort-Object {[version]$_} -Unique)
    if ($PSCmdlet.ParameterSetName -eq 'Range') {
        $release.minimumUpgradeFromVersion=$MinimumUpgradeFromVersion
    } else {
        $null=$release.Remove('minimumUpgradeFromVersion')
    }
    $manifest=Get-WorkerChild $stage 'release.json'
    Write-WorkerJson $manifest $release
    if($Certificate){
        $content=[Security.Cryptography.Pkcs.ContentInfo]::new([IO.File]::ReadAllBytes($manifest))
        $cms=[Security.Cryptography.Pkcs.SignedCms]::new($content,$true)
        $signer=[Security.Cryptography.Pkcs.CmsSigner]::new($Certificate)
        $signer.IncludeOption=[Security.Cryptography.X509Certificates.X509IncludeOption]::ExcludeRoot
        $cms.ComputeSignature($signer,$true)
        $cms.CheckSignature($true)
        [IO.File]::WriteAllBytes((Get-WorkerChild $stage 'release.json.p7s'),$cms.Encode())
    }
    $null=Test-WorkerPackage $stage -ExpectedManifestSha256 (Get-FileHash -LiteralPath $manifest).Hash
    Assert-WorkerNoDeploymentScripts $stage
    [IO.Compression.ZipFile]::CreateFromDirectory($stage,$tempZip,[IO.Compression.CompressionLevel]::Optimal,$false)
    if((Get-Item -LiteralPath $tempZip).Length -gt 256MB){throw '正式安装包超出桌面的下载上限。'}
    if (Test-Path -LiteralPath (Join-Path $stage 'installation-maintenance.v1')) {
        Import-Module (Join-Path $PSScriptRoot '../release/WindowsPayload.psm1') -Force
        Assert-CrsWindowsPayload $stage 'worker-release' 307MB
        Assert-CrsWindowsArchive $tempZip
    }
    [IO.File]::Move($tempZip,$zip)
    Write-Output $zip
} finally {
    [IO.File]::Delete($tempZip)
    if([IO.Directory]::Exists($stage)){
        $checkedStage=Get-WorkerChild $outputRoot ([IO.Path]::GetFileName($stage))
        if($checkedStage -eq $stage){
            $null=@(Get-WorkerFiles $checkedStage)
            [IO.Directory]::Delete($checkedStage,$true)
        }
    }
}
