#Requires -Version 7.4
$ErrorActionPreference='Stop'
$repository=Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repository 'tools/background/WorkerMaintenance.psm1') -Force
$tempRoot=[IO.Path]::GetTempPath()
$name='CRS.WorkerReleaseTest-'+[Guid]::NewGuid().ToString('N')
$root=Get-WorkerChild $tempRoot $name
$source=Join-Path $root 'package'
$null=[IO.Directory]::CreateDirectory($source)
$rsa=[Security.Cryptography.RSA]::Create(2048)
try {
    Set-Content (Join-Path $source 'CRS.Worker.Service.exe') -Value 'synthetic worker binary'
    Set-Content (Join-Path $source 'trusted-background-plugins.json') -Value '[]'
    $files=@{}
    Get-ChildItem $source -File | ForEach-Object {$files[$_.Name]=(Get-FileHash $_.FullName).Hash}
    Write-WorkerJson (Join-Path $source 'release.json') @{
        format=1;product='CRS.Worker.Service';version='2.0.1';files=$files;development=$true
        maintenanceFormat=1;upgradeFromVersions=@('2.0.0')
    }
    $request=[Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=CRS signed release fixture',$rsa,
        [Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $usage=[Security.Cryptography.OidCollection]::new()
    $null=$usage.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usage,$true))
    $cert=$request.CreateSelfSigned([DateTimeOffset]::Now.AddHours(-1),[DateTimeOffset]::Now.AddHours(1))
    try {
        $arguments=@{PackageDirectory=$source;ExpectedVersion='2.0.1';UpgradeFromVersions=@('2.0.0');Certificate=$cert;OutputDirectory=(Join-Path $root 'release')}
        $zip=& (Join-Path $repository 'tools/background/New-WorkerGitHubRelease.ps1') @arguments
        $expanded=Join-Path $root 'expanded'
        [IO.Compression.ZipFile]::ExtractToDirectory($zip,$expanded)
        $manifest=Test-WorkerPackage $expanded -Development
        if($manifest.desktopProtocol -ne 2 -or $manifest.development -ne $false -or $manifest.version -ne '2.0.1'){
            throw '签名发行版本、协议或正式标记有误。'
        }
        $content=[Security.Cryptography.Pkcs.ContentInfo]::new([IO.File]::ReadAllBytes((Join-Path $expanded 'release.json')))
        $cms=[Security.Cryptography.Pkcs.SignedCms]::new($content,$true)
        $cms.Decode([IO.File]::ReadAllBytes((Join-Path $expanded 'release.json.p7s')))
        $cms.CheckSignature($true)
        if($cms.SignerInfos[0].Certificate.Thumbprint -ne $cert.Thumbprint){throw '签名证书不符。'}
        'PASS Worker 更新：ZIP、正式发行清单、通信协议、签名和文件索引。'
        $rejected=$false
        try {$null=Test-WorkerPackage $expanded $cert.Thumbprint}catch{$rejected=$true}
        if(-not $rejected){throw '正式维护接受了未安装在信任链的测试证书。'}
        'PASS Worker 更新：仅提供证书指纹无法让未经信任的签名通过正式验证。'

        Import-Module (Join-Path $repository 'tools/background/WorkerUpgradeTransaction.psm1') -Force
        $data=Join-Path $root 'data'
        $null=[IO.Directory]::CreateDirectory($data)
        $service=@{Disable={throw '禁止控制服务'}}
        $rejected=$false
        try {
            Invoke-WorkerUpgradeTransaction -Data $data -Program $expanded -Source $source -Service $service `
                -Publisher $cert.Thumbprint -AllowInstalledDevelopmentPackage
        } catch {$rejected=$_.Exception.Message -match 'release\.json\.p7s'}
        if(-not $rejected -or (Read-WorkerUpgrade $data)){throw '兼容已安装开发包时仍须在创建事务前核验候选签名。'}
        'PASS Worker 更新：开发版过渡开关不允许安装未签名候选。'

        $arguments.Remove('Certificate')
        $unsigned=& (Join-Path $repository 'tools/background/New-WorkerGitHubRelease.ps1') @arguments
        if((Split-Path $unsigned -Leaf) -cne 'CRS.Worker.Service-win-x64-unsigned.zip'){throw '无签名包必须使用单独的资产名称。'}
        $legacyRejected=$false
        try {
            $null=& (Join-Path $repository 'tools/background/New-WorkerWindowsDeployment.ps1') -ArchivePath $unsigned `
                -Version '2.0.1' -OutputDirectory $arguments.OutputDirectory
        } catch { $legacyRejected=$_.Exception.Message -match '必须使用.*C# 安装管理器' }
        if(-not $legacyRejected){throw '旧 PowerShell 部署 ZIP 入口未被关闭。'}
        'PASS Worker 部署：不再生成依赖 PowerShell 的旧部署 ZIP；必须提供 C# 安装管理器。'

        # The exact omission that blocked 2.0.9 -> 2.0.10 must not be possible in a range release.
        $rangeManifest = Get-Content -LiteralPath (Join-Path $source 'release.json') -Raw | ConvertFrom-Json -AsHashtable
        $rangeManifest.version = '2.0.11'
        Write-WorkerJson (Join-Path $source 'release.json') $rangeManifest
        $rangeZip = & (Join-Path $repository 'tools/background/New-WorkerGitHubRelease.ps1') -PackageDirectory $source `
            -ExpectedVersion '2.0.11' -MinimumUpgradeFromVersion '2.0.5' -OutputDirectory (Join-Path $root 'range-release')
        $rangeExpanded = Join-Path $root 'range-expanded'
        [IO.Compression.ZipFile]::ExtractToDirectory($rangeZip,$rangeExpanded)
        $rangeRelease = Test-WorkerPackage $rangeExpanded -ExpectedManifestSha256 (Get-FileHash -LiteralPath (Join-Path $rangeExpanded 'release.json')).Hash
        if ($rangeRelease.minimumUpgradeFromVersion -cne '2.0.5' -or
            ($rangeRelease.upgradeFromVersions -join ',') -cne '2.0.5,2.0.6,2.0.7,2.0.8,2.0.9,2.0.10') {
            throw 'Generated legacy compatibility list is incomplete or inconsistent.'
        }
        $rangeManifest.version = '2.0.1'
        Write-WorkerJson (Join-Path $source 'release.json') $rangeManifest
        'PASS Worker release contains the minimum and every intervening patch including 2.0.9 and 2.0.10.'

        # Even an inventoried and correctly hashed script must be forbidden in the raw official ZIP.
        $sourceManifest = Get-Content -LiteralPath (Join-Path $source 'release.json') -Raw | ConvertFrom-Json -AsHashtable
        $nested = Join-Path $source 'Plugins'
        $null = New-Item -ItemType Directory -Path $nested
        foreach ($extension in @('PS1','psm1','psd1','ps1xml','cmd','bat','sh')) {
            $relative = "Plugins/forbidden.$extension"
            $script = Join-Path $source $relative
            Set-Content -LiteralPath $script -Value '# test fixture only'
            $sourceManifest.files[$relative] = (Get-FileHash -LiteralPath $script).Hash
            Write-WorkerJson (Join-Path $source 'release.json') $sourceManifest
            $arguments.OutputDirectory = Join-Path $root ("forbidden-" + $extension)
            $rejected = $false
            try { $null = & (Join-Path $repository 'tools/background/New-WorkerGitHubRelease.ps1') @arguments }
            catch { $rejected = $_.Exception.Message -match '发行载荷包含禁止的脚本文件' }
            if (-not $rejected) { throw "Official Worker ZIP accepted $relative." }
            Remove-Item -LiteralPath $script
            $null = $sourceManifest.files.Remove($relative)
        }
        Write-WorkerJson (Join-Path $source 'release.json') $sourceManifest
        'PASS Worker 正式 ZIP 拒绝已登记和哈希匹配的嵌套脚本文件。'
    } finally {$cert.Dispose()}
} finally {
    $rsa.Dispose()
    $checkedRoot=Get-WorkerChild $tempRoot $name
    if($checkedRoot -eq $root){
        $null=@(Get-WorkerFiles $checkedRoot)
        [IO.Directory]::Delete($checkedRoot,$true)
    }
}
