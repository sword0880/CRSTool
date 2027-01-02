# 仅供一次性空白托管机使用，测试资料全部由合成夹具产生。
param([Parameter(Mandatory)][string]$Fixture,[Parameter(Mandatory)][string]$Expected)
$ErrorActionPreference='Stop'
$name='CRSBackgroundService'
$homeDir=Join-Path $env:ProgramData ('CRS-Recovery-'+[guid]::NewGuid().ToString('N'))
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or (Get-Service $name -ErrorAction SilentlyContinue) -or
    (Test-Path "$env:ProgramData\CRS\Background") -or (Test-Path R:\) -or $Expected -notmatch '^[A-F0-9]{64}$') { throw 'Requires clean disposable runner.' }
function Invoke-ScChecked {
    & sc.exe @args
    if ($LASTEXITCODE) { throw "SCM failed: $LASTEXITCODE" }
}
function Protect-StageDirectory([string]$Path) {
    $null=New-Item -ItemType Directory -Path $Path
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    foreach($sid in 'S-1-5-18','S-1-5-32-544',$serviceSid) {
        $rights=if($sid -eq $serviceSid){'Modify'}else{'FullControl'}
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),$rights,'ObjectInherit,ContainerInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function Invoke-StageProbe([string]$Mode) {
    $result=Join-Path $homeDir 'status\result'
    if(Test-Path $result){Remove-Item -LiteralPath $result}
    Invoke-ScChecked start $name $Mode
    $s=[ServiceProcess.ServiceController]::new($name)
    try { $s.WaitForStatus('Stopped',[TimeSpan]::FromMinutes(3)) } finally { $s.Dispose() }
    if($Mode -eq 'cut'){
        if((Test-Path $result) -or !(Test-Path "$homeDir\cut\pending\target-key\service-key.dpapi") -or (Test-Path "$homeDir\cut\verified")){throw 'Wrong crash boundary.'}
    }elseif($Mode -eq 'activation-cut'){
        if((Test-Path $result) -or (Test-Path 'R:\ActivationRetry\pending') -or
            !(Test-Path 'R:\ActivationRetry\active\proof.bin' -PathType Leaf) -or
            !(Test-Path 'R:\ActivationRetry\active\service-key.dpapi' -PathType Leaf)){
            throw 'Wrong activation commit boundary.'
        }
    }elseif($Mode -eq 'committed-cut'){
        $ready=Join-Path $homeDir 'restore\verified'
        if((Test-Path $result) -or (Test-Path "$homeDir\restore\pending") -or
            !(Test-Path "$ready\receipt.bin" -PathType Leaf) -or !(Test-Path "$ready\target-key\service-key.dpapi" -PathType Leaf)){
            throw 'Wrong post-commit crash boundary.'
        }
    }else{
        $message=Get-Content -Raw -LiteralPath $result
        if($message -cne 'PASS'){throw "$Mode failed $message"}
    }
    Write-Host "PASS Windows LocalService recovery $Mode"
}
$null=New-Item -ItemType Directory -Path $homeDir
Copy-Item -LiteralPath "$Fixture\handoff.json","$Fixture\windows-transfer.crsw" -Destination $homeDir
$bin='tests\CRS.Tests.Background\bin\Release\net10.0-windows'
Copy-Item -LiteralPath $bin -Destination "$homeDir\probe" -Recurse
$exe="$homeDir\probe\CRS.Tests.Background.exe"
$package=Join-Path $env:RUNNER_TEMP 'crs-target-package'
./tests/Publish-BackgroundService.ps1 -OutputDirectory $package
Import-Module ./tools/background/WorkerMaintenance.psm1 -Force
$null=Test-WorkerPackage -Directory $package -Development
(Get-FileHash "$package\release.json").Hash | Set-Content "$homeDir\target.txt" -Encoding ascii
$cmd='"'+$exe+'" --windows-stage-fixture "'+$homeDir+'" '+$Expected
Invoke-ScChecked create $name binPath= $cmd start= demand obj= 'NT AUTHORITY\LocalService'
try {
    Invoke-ScChecked sidtype $name unrestricted
    $serviceSid=([Security.Principal.NTAccount]::new('NT SERVICE',$name)).Translate([Security.Principal.SecurityIdentifier]).Value
    foreach($leaf in 'status','restore','cut','wrong'){Protect-StageDirectory (Join-Path $homeDir $leaf)}
    foreach($mode in 'wrong','cut','interrupted','committed-cut','verify'){Invoke-StageProbe $mode}
    # 只移动隔离合成件。缺件时不得补发密钥或重新签发回执。
    foreach($item in @{'missing-key'='target-key\service-key.dpapi';'missing-receipt'='receipt.bin'}.GetEnumerator()){
        $path=Join-Path "$homeDir\restore\verified" $item.Value
        [IO.File]::Move($path,"$path.held")
        try {
            Invoke-StageProbe $item.Key
            if(Test-Path -LiteralPath $path){throw 'Missing recovery evidence was regenerated.'}
        } finally {[IO.File]::Move("$path.held",$path)}
    }
    Invoke-StageProbe verify

    # 只在本次新建、独立挂载的 96 MiB 虚拟磁盘上制造空间不足。
    $disk=Join-Path $homeDir 'scratch.vhd'
    $script=Join-Path $homeDir 'disk.txt'
    @("create vdisk file=""$disk"" maximum=96 type=expandable","select vdisk file=""$disk""",'attach vdisk','create partition primary','format quick fs=ntfs label=CRSProbe','assign letter=R') | Set-Content $script -Encoding ascii
    diskpart /s $script
    if($LASTEXITCODE){throw 'VHD setup failed.'}
    try {
        $vol=Get-DiskImage -ImagePath $disk | Get-Disk | Get-Partition | Get-Volume | Where-Object DriveLetter -eq 'R'
        if(!$vol -or $vol.FileSystemLabel -ne 'CRSProbe' -or $vol.Size -gt 96MB){throw 'Unverified test disk.'}
        Protect-StageDirectory 'R:\CRS-Stage'
        Protect-StageDirectory 'R:\ActivationFull'
        [guid]::NewGuid().ToString('N') | Set-Content "$homeDir\activation-request.txt" -Encoding ascii
        $file=[IO.File]::Open('R:\filler','CreateNew','Write','None')
        try {
            $block=[byte[]]::new(4096)
            for($i=0;$i -lt 24576;$i++){$file.Write($block,0,$block.Length)}
        } catch {if(($_.Exception.GetBaseException().HResult -band 65535) -notin 39,112){throw}}
        finally {$file.Dispose()}
        Invoke-StageProbe full
        Invoke-StageProbe activation-full
        # 保留失败目录，在同一虚拟卷释放合成占位文件后，换空目录重试。
        Remove-Item -LiteralPath 'R:\filler'
        Protect-StageDirectory 'R:\CRS-Retry'
        Invoke-StageProbe retry
        Invoke-StageProbe verify-retry
        Protect-StageDirectory 'R:\ActivationRetry'
        Invoke-StageProbe activation-prepare
        Invoke-StageProbe activation-cut
        Invoke-StageProbe activation-verify
        if(Test-Path 'R:\ActivationFull\active'){throw 'Failed activation became usable.'}
        if(Test-Path 'R:\CRS-Stage\verified'){throw 'Failed stage became usable.'}
        Invoke-StageProbe verify
    } finally {Dismount-DiskImage -ImagePath $disk}
} finally {Invoke-ScChecked delete $name}
