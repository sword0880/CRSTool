# 由桌面内嵌到管理员 PowerShell 命令。压缩包内容只能在受保护目录内通过签名及文件核验后执行。
$env:PSModulePath=[IO.Path]::Combine($PSHOME,'Modules')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$stage=$null
$exitCode=2
try {
    $machine=[Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine','Registry64')
    try {
        $policy=$machine.OpenSubKey('SOFTWARE\CRS\WorkerUpdates')
        if(-not $policy){throw '受信发布者未配置。'}
        try {$publisher=$policy.GetValue('PublisherThumbprint')}finally{$policy.Dispose()}
    } finally {$machine.Dispose()}
    if($publisher -isnot [string] -or $publisher -cnotmatch '^[0-9a-fA-F]{40}$'){throw '受信发布者指纹未配置。'}
    $root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'CRS'
    $maintenance=Join-Path $root 'Background/WorkerMaintenance.psm1'
    for($current=$maintenance;$current;$current=[IO.Path]::GetDirectoryName($current)){
        if([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint){throw '安装路径含链接。'}
    }
    Import-Module -Name $maintenance -Force

    $stageName='WorkerUpdate-'+[Guid]::NewGuid().ToString('N')
    $stage=Get-WorkerChild $root $stageName
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $inherit=[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
    foreach($sidText in @('S-1-5-18','S-1-5-32-544')){
        $sid=[Security.Principal.SecurityIdentifier]::new($sidText)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl',$inherit,'None','Allow'))
    }
    [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($stage),$acl)
    Expand-VerifiedArchive $archivePath $stage $expectedHash

    $candidate=Test-WorkerPackage $stage $publisher
    if($candidate.version -ne $expectedVersion -or -not $candidate.ContainsKey('desktopProtocol') -or
        $candidate.desktopProtocol -ne $expectedProtocol -or -not $candidate.ContainsKey('development') -or
        $candidate.development -isnot [bool] -or $candidate.development){throw '签名发行的版本或桌面协议不符。'}
    if(-not $candidate.files.ContainsKey('Upgrade-Service.ps1')){throw '签名发行缺少升级入口。'}
    $upgrade=Get-WorkerChild $stage 'Upgrade-Service.ps1'
    $exitCode=3
    & $upgrade -PackageDirectory $stage -TrustedPublisherThumbprint $publisher -AllowInstalledDevelopmentPackage -StartupTimeoutSeconds 420
    $exitCode=0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
} finally {
    if($stage -and [IO.Directory]::Exists($stage)){
        try {
            $checkedStage=Get-WorkerChild $root $stageName
            if($checkedStage -eq $stage){
                $null=@(Get-WorkerFiles $checkedStage)
                [IO.Directory]::Delete($checkedStage,$true)
            }
        } catch { [Console]::Error.WriteLine('无法清理安装暂存目录。') }
    }
}
exit $exitCode
