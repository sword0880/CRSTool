#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('linux-x64','linux-arm64')][string]$RuntimeIdentifier='linux-x64',
    [ValidateSet('Release','Debug')][string]$Configuration='Release',
    [switch]$NoRestore
)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
$output=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path -LiteralPath $output){throw 'Linux 试运行包需要新的输出目录。'}
$null=New-Item -Path $output -ItemType Directory

function Publish-Project([string]$relative, [string]$destination){
    $project=Join-Path $repo $relative
    if(!$NoRestore){
        & dotnet restore $project --locked-mode -m:1
        if($LASTEXITCODE -ne 0){throw "Linux 试运行包依赖还原失败：$relative"}
    }
    & dotnet publish $project -c $Configuration --no-self-contained --no-restore -p:UseAppHost=false -m:1 -o $destination
    if($LASTEXITCODE -ne 0){throw "Linux 试运行包发布失败：$relative"}
    $runtimes=Join-Path $destination 'runtimes'
    if(!(Test-Path -LiteralPath $runtimes -PathType Container)){return}
    foreach($folder in Get-ChildItem -LiteralPath $runtimes -Directory){
        if($folder.Name -eq $RuntimeIdentifier){continue}
        $path=(Resolve-Path -LiteralPath $folder.FullName).Path
        if(!$path.StartsWith($output+[IO.Path]::DirectorySeparatorChar,[StringComparison]::Ordinal) -or
            ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)){
            throw '原生运行时筛选路径超出新发行目录。'
        }
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}

function Assert-NativeSqlCipher([string]$directory){
    $file=Join-Path $directory "runtimes/$RuntimeIdentifier/native/libe_sqlcipher.so"
    $inputStream=[IO.File]::OpenRead($file)
    try{
        $header=[byte[]]::new(20)
        $inputStream.ReadExactly($header)
        $machine=if($RuntimeIdentifier -eq 'linux-x64'){62}else{183}
        if($header[0] -ne 127 -or $header[1] -ne 69 -or $header[2] -ne 76 -or $header[3] -ne 70 -or
            $header[4] -ne 2 -or $header[5] -ne 1 -or $header[18] -ne $machine -or $header[19] -ne 0){
            throw "SQLCipher 原生文件与目标架构不符：$RuntimeIdentifier"
        }
    }
    finally{$inputStream.Dispose()}
}

Publish-Project 'src/Worker/CRS.Worker.Service.Linux' $output
if(!(Test-Path -LiteralPath (Join-Path $output 'Runner/CRS.Worker.PluginRunner.dll'))){throw '缺少独立 Linux Runner。'}
Assert-NativeSqlCipher $output
$maintenanceSource = Join-Path $repo 'tools/background/linux'
Copy-Item -LiteralPath (Join-Path $maintenanceSource 'crs-worker-trial.service') -Destination $output
foreach($profile in @('20-worker-online.conf','30-worker-smtp.conf','40-worker-webhook.conf')){
    $profileText=[IO.File]::ReadAllText((Join-Path $maintenanceSource $profile))
    [IO.File]::WriteAllText((Join-Path $output $profile), $profileText.Replace("`r`n", "`n"))
}

# 现场首装、验包与升级使用和发行清单绑定的同一套维护入口。
$maintenance = Join-Path $output 'maintenance'
$null = New-Item -Path $maintenance -ItemType Directory
foreach ($script in @('Install-WorkerTrial.sh', 'Upgrade-WorkerTrial.sh', 'Verify-WorkerTrialPackage.sh',
        'WorkerTrialNetwork.sh', 'WorkerTrialNetworkTransaction.sh', 'WorkerTrialSnapshot.sh')) {
    $scriptText = [IO.File]::ReadAllText((Join-Path $maintenanceSource $script))
    [IO.File]::WriteAllText((Join-Path $maintenance $script), $scriptText.Replace("`r`n", "`n"))
}

$heartbeat=@{id='crs.heartbeat';version='2.0.0';hostContract='2.0';backgroundEntry=@{assembly='CRS.Plugins.Heartbeat.dll';type='CRS.Plugins.Heartbeat.HeartbeatEntry'}}
$national=Get-Content -LiteralPath (Join-Path $repo 'src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/plugin.json') -Raw | ConvertFrom-Json -AsHashtable
$xueqiu=Get-Content -LiteralPath (Join-Path $repo 'src/Plugins/XueqiuWatch/plugin.json') -Raw | ConvertFrom-Json -AsHashtable
$index=@()
foreach($plugin in @(
    @{project='src/Plugins/CRS.Plugins.Heartbeat';manifest=$heartbeat;native=$false},
    @{project='src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs';manifest=$national;native=$true},
    @{project='src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs';manifest=$xueqiu;native=$true}
)){
    $manifest=$plugin.manifest
    $directory="$($manifest.id)/$($manifest.version)"
    $destination=Join-Path $output "Plugins/$directory"
    Publish-Project $plugin.project $destination
    if($plugin.native){Assert-NativeSqlCipher $destination}
    if(!(Test-Path -LiteralPath (Join-Path $destination $manifest.backgroundEntry.assembly))){throw '后台入口程序集缺失。'}
    @{id=$manifest.id;version=$manifest.version;hostContract=$manifest.hostContract;backgroundEntry=$manifest.backgroundEntry} |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $destination 'plugin.json') -Encoding utf8NoBOM
    $files=@{}
    foreach($file in Get-ChildItem -LiteralPath $destination -Recurse -File){
        $relative=[IO.Path]::GetRelativePath($destination,$file.FullName).Replace('\','/')
        $files[$relative]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    $index+=@{id=$manifest.id;version=$manifest.version;directory=$directory;files=$files}
}
ConvertTo-Json -InputObject $index -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'trusted-background-plugins.json') -Encoding utf8NoBOM
$platformPath = Join-Path $output 'RELEASE_PLATFORM'
[IO.File]::WriteAllText($platformPath, "$RuntimeIdentifier`n")
$releaseManifest = Join-Path $output 'SHA256SUMS'
$releaseFiles = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($file in Get-ChildItem -LiteralPath $output -Recurse -File) {
    $relative = [IO.Path]::GetRelativePath($output, $file.FullName).Replace('\','/')
    if ($relative -cnotmatch '^[A-Za-z0-9_.+-]+(/[A-Za-z0-9_.+-]+)*$') { throw "Linux 试运行包的文件名不受支持：$relative" }
    $releaseFiles.Add($relative, (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())
}
$releaseLines = foreach ($entry in $releaseFiles.GetEnumerator()) { "$($entry.Value)  $($entry.Key)" }
[IO.File]::WriteAllText($releaseManifest, ($releaseLines -join "`n") + "`n")
Write-Output "已生成 Linux 试运行包：$output ($RuntimeIdentifier)"
Write-Output "发行清单 SHA256：$((Get-FileHash -LiteralPath $releaseManifest -Algorithm SHA256).Hash.ToLowerInvariant())"
