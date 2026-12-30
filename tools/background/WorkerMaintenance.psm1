Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-WorkerNoLinks([string]$Path) {
    for ($current = [IO.Path]::GetFullPath($Path); $current; $current = [IO.Path]::GetDirectoryName($current)) {
        # 每个文件仍逐级重新检查；直接读取属性，避免数千文件反复构造PowerShell提供程序对象。
        try { $attributes = [IO.File]::GetAttributes($current) }
        catch [IO.FileNotFoundException] { continue }
        catch [IO.DirectoryNotFoundException] { continue }
        if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw '维护路径不可包含链接。' }
    }
}
function Get-WorkerChild([string]$Root, [string]$Relative) {
    if ([string]::IsNullOrWhiteSpace($Relative) -or [IO.Path]::IsPathRooted($Relative) -or
        $Relative.Contains(':') -or @($Relative.Replace('\','/').Split('/') | Where-Object { $_ -in @('','..','.') }).Count) { throw '维护相对路径无效。' }
    $base = [IO.Path]::GetFullPath($Root).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $path = [IO.Path]::GetFullPath((Join-Path $base $Relative))
    if (-not $path.StartsWith($base + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw '维护路径越界。' }
    Assert-WorkerNoLinks $path
    return $path
}
function Assert-WorkerColdRecoveryInactive([string]$Data) {
    if (Test-Path -LiteralPath (Get-WorkerChild $Data 'maintenance/cold-recovery.json')) {
        throw '源 Worker 仍处于冷备停写状态。请由管理员决定接管或显式恢复 Windows 调度。'
    }
}
function New-WorkerPrivateStage([string]$ProgramFiles) {
    $stage=Get-WorkerChild $ProgramFiles ('CRS-WorkerDeploy-'+[Guid]::NewGuid().ToString('N'))
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sidText in @('S-1-5-18','S-1-5-32-544')) {
        $sid=[Security.Principal.SecurityIdentifier]::new($sidText)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    $null=[IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($stage),$acl)
    return $stage
}
function Suspend-WorkerAutomaticCleanup([string]$Program,[string]$Name='CRSBackgroundService') {
    if((Get-Service -Name $Name).Status -ne 'Running'){return}
    $release=Get-Content -LiteralPath (Get-WorkerChild $Program 'release.json') -Raw|ConvertFrom-Json -AsHashtable
    # 旧版没有后台自动清理，无需调用新命令；新版先取消自动任务，再申请维护锁。
    if(-not $release.ContainsKey('automaticCleanupProtocol')){return}
    if($release.automaticCleanupProtocol -ne 1){throw '自动清理维护协议不受支持。'}
    & (Get-WorkerChild $Program 'CRS.Worker.Service.exe') --pause-auto-cleanup | Out-Null
    if($LASTEXITCODE -ne 0){throw '后台自动清理未能暂停，未开始升级维护。'}
}
function Get-WorkerFiles([string]$Root,[switch]$ExcludeMaintenance) {
    Assert-WorkerNoLinks $Root
    $base=[IO.Path]::GetFullPath($Root)
    $pending = [Collections.Generic.Stack[string]]::new(); $pending.Push($base)
    $count = 0
    while ($pending.Count) {
        foreach ($entry in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '维护文件数量超限或包含链接。' }
            # 旧维护归档本就不属于本次业务快照；必须在遍历前排除，不能先扫描十万旧文件再过滤。
            # 仍检查归档根是否为链接；实际业务树、每份快照及程序包仍保留原十万条目上限与逐路径检查。
            if($ExcludeMaintenance -and $entry.PSIsContainer -and $entry.FullName.Equals((Join-Path $base 'maintenance'),[StringComparison]::OrdinalIgnoreCase)){continue}
            if (++$count -gt 100000) { throw '维护文件数量超限或包含链接。' }
            if ($entry.PSIsContainer) { $pending.Push($entry.FullName) } else { $entry }
        }
    }
}
# Build/acceptance only: Windows distribution must never depend on shipped shell scripts.
function Assert-WorkerNoDeploymentScripts([string]$Root) {
    $scriptExtensions = @('.ps1','.psm1','.psd1','.ps1xml','.psc1','.pssc','.psrc','.cmd','.bat','.sh')
    foreach ($file in Get-WorkerFiles $Root) {
        if ($file.Extension -in $scriptExtensions) {
            throw "正式 Windows 发行载荷包含禁止的脚本文件：$($file.FullName)"
        }
    }
}
function Write-WorkerJson([string]$Path, $Value) {
    Assert-WorkerNoLinks $Path
    $temporary = $Path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $Value -Depth 12))
    $output = [IO.FileStream]::new($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $output.Write($bytes); $output.Flush($true) } finally { $output.Dispose() }
    [IO.File]::Move($temporary, $Path, $true)
}
function Read-WorkerUpgrade([string]$Data) {
    $path = Get-WorkerChild $Data 'maintenance/upgrade.json'
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    $inputStream = [IO.FileStream]::new($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    try {
        if ($inputStream.Length -gt 16384) { throw '维护日志超限。' }
        $reader = [IO.StreamReader]::new($inputStream)
        try { $record = $reader.ReadToEnd() | ConvertFrom-Json -AsHashtable } finally { $reader.Dispose() }
    } finally { $inputStream.Dispose() }
    $stages = @('Prepared','BackedUp','Staged','Switched','Starting','Healthy','Committed','RollingBack','RolledBack','NeedsManualRepair')
    $parsedId = [Guid]::Empty; $parsedVersion = $null
    if ($record.Format -ne 1 -or -not [Guid]::TryParseExact($record.Id,'N',[ref]$parsedId) -or $record.Stage -notin $stages -or
        $record.PreviousReleaseHash -notmatch '^[a-fA-F0-9]{64}$' -or $record.CandidateReleaseHash -notmatch '^[a-fA-F0-9]{64}$' -or
        -not [Version]::TryParse($record.PreviousVersion,[ref]$parsedVersion) -or -not [Version]::TryParse($record.CandidateVersion,[ref]$parsedVersion) -or
        $record.NewFactsPossible -isnot [bool] -or ($record.Stage -in @('Starting','Healthy','Committed') -and -not $record.NewFactsPossible) -or
        ($record.Stage -in @('Switched','Starting','Healthy','Committed') -and -not $record.BackupManifestHash) -or
        ($record.Stage -eq 'RolledBack' -and $record.NewFactsPossible) -or
        ($record.BackupManifestHash -and $record.BackupManifestHash -notmatch '^[a-fA-F0-9]{64}$')) { throw '维护日志格式或状态无效。' }
    return $record
}
function Set-WorkerUpgradeStage([string]$Data, [hashtable]$Record, [string]$Stage) {
    $Record.Stage = $Stage; $Record.UpdatedUtc = [DateTimeOffset]::UtcNow.ToString('O')
    Write-WorkerJson (Get-WorkerChild $Data 'maintenance/upgrade.json') $Record
}
function Get-WorkerStorageMigrationSeconds([hashtable]$Release) {
    if(-not $Release.ContainsKey('storageMigrations')){return 0}
    $plans=$Release.storageMigrations
    if($plans -isnot [array] -or $plans.Count -gt 4){throw '存储维护计划必须是有界数组。'}
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $seconds=0
    foreach($plan in $plans){
        if($plan -isnot [Collections.IDictionary] -or $plan.Count -ne 3 -or
            -not $plan.Contains('pluginId') -or -not $plan.Contains('migrationId') -or -not $plan.Contains('timeoutSeconds') -or
            $plan.pluginId -isnot [string] -or $plan.pluginId -cnotmatch '^[a-z0-9][a-z0-9.-]{0,79}$' -or
            $plan.migrationId -isnot [string] -or $plan.migrationId -cnotmatch '^[a-z0-9][a-z0-9.-]{0,79}$' -or
            ($plan.timeoutSeconds -isnot [int] -and $plan.timeoutSeconds -isnot [long]) -or
            $plan.timeoutSeconds -lt 1 -or $plan.timeoutSeconds -gt 600 -or -not $seen.Add($plan.pluginId)){throw '存储维护计划字段、期限或插件唯一性无效。'}
        $seconds+=$plan.timeoutSeconds
    }
    if($seconds -gt 1200 -or ($plans.Count -gt 0 -and -not $Release.files.Contains('Runner/CRS.Worker.PluginRunner.exe'))){throw '存储维护总期限超限或缺少独立Runner。'}
    return $seconds
}
function Test-WorkerPackage([string]$Directory, [string]$Publisher, [switch]$Development,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedManifestSha256) {
    $root = [IO.Path]::GetFullPath($Directory)
    Assert-WorkerNoLinks $root
    $releasePath = Get-WorkerChild $root 'release.json'
    if ((Get-Item -LiteralPath $releasePath).Length -gt 2MB) { throw '发行清单超限。' }
    $bytes = [IO.File]::ReadAllBytes($releasePath)
    if ($ExpectedManifestSha256 -and
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -ne $ExpectedManifestSha256) {
        throw '发行清单 SHA-256 不一致。'
    }
    $release = [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF) | ConvertFrom-Json -AsHashtable
    $version = $null
    if ($release.format -ne 1 -or $release.product -ne 'CRS.Worker.Service' -or
        -not [Version]::TryParse($release.version,[ref]$version) -or $release.files -isnot [Collections.IDictionary] -or
        $release.files.Count -lt 1 -or $release.files.Count -gt 10000) { throw '发行格式不兼容。' }
    if (-not $Development -and -not $ExpectedManifestSha256) {
        if (-not $Publisher) { throw '正式维护必须指定外部受信发布者指纹。' }
        Add-Type -AssemblyName System.Security.Cryptography.Pkcs
        $cms = [Security.Cryptography.Pkcs.SignedCms]::new([Security.Cryptography.Pkcs.ContentInfo]::new($bytes), $true)
        $cms.Decode([IO.File]::ReadAllBytes((Get-WorkerChild $root 'release.json.p7s')))
        $cms.CheckSignature($false)
        if ($cms.SignerInfos.Count -ne 1 -or $cms.SignerInfos[0].Certificate.Thumbprint -ne $Publisher) { throw '发行签名发布者不受信。' }
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in $release.files.Keys) {
        if ($relative -in @('release.json','release.json.p7s') -or $release.files[$relative] -notmatch '^[a-fA-F0-9]{64}$') { throw '发行文件索引无效。' }
        $file = Get-WorkerChild $root $relative
        if (-not $seen.Add($file)) { throw '发行包含重复目标路径。' }
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $release.files[$relative]) { throw '发行文件哈希不一致。' }
    }
    foreach ($file in Get-WorkerFiles $root) {
        $relative = [IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
        if ($relative -notin @('release.json','release.json.p7s') -and -not $release.files.ContainsKey($relative)) { throw '发行包含未登记文件。' }
    }
    if (-not $release.files.ContainsKey('CRS.Worker.Service.exe') -or -not $release.files.ContainsKey('trusted-background-plugins.json')) { throw '发行缺少Worker入口或插件索引。' }
    $null=Get-WorkerStorageMigrationSeconds $release
    return $release
}

$script:WorkerPluginProfiles = [ordered]@{
    'crs.xueqiu-watch' = @{
        Name='XueqiuWatch'; Tag='plugin-xueqiu-watch-v'; Schema=1; Marker='xueqiuPluginUpgradeFromSha256'
        Project='XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs'; Manifest='XueqiuWatch/plugin.json'
        Assembly='CRS.Plugins.XueqiuWatch.Jobs.dll'; EntryType='CRS.Plugins.XueqiuWatch.Jobs.XueqiuBackgroundEntry'; MigrationType=$null
    }
    'crs.national-team' = @{
        Name='NationalTeam'; Tag='plugin-national-team-v'; Schema=2; Marker='nationalTeamPluginUpgradeFromSha256'
        Project='NationalTeam/CRS.Plugins.NationalTeam.Jobs'; Manifest='NationalTeam/CRS.Plugins.NationalTeamWatch/plugin.json'
        Assembly='CRS.Plugins.NationalTeam.Jobs.dll'; EntryType='CRS.Plugins.NationalTeam.Jobs.NationalTeamBackgroundEntry'
        MigrationType='CRS.Plugins.NationalTeam.Jobs.NationalTeamStorageMigrationEntry'
    }
    'crs.equity-research' = @{
        Name='EquityResearch'; Tag='plugin-equity-research-v'; Schema=1; Marker='equityResearchPluginUpgradeFromSha256'
        Project='EquityResearch/CRS.Plugins.EquityResearch.Jobs'; Manifest='EquityResearch/plugin.json'
        Assembly='CRS.Plugins.EquityResearch.Jobs.dll'; EntryType='CRS.Plugins.EquityResearch.Jobs.EquityResearchBackgroundEntry'; MigrationType=$null
    }
}

function Get-WorkerPluginUpdateProfile([string]$PluginId) {
    if ($PluginId -cnotin $script:WorkerPluginProfiles.Keys) { throw '此后台插件没有独立更新通道。' }
    return $script:WorkerPluginProfiles[$PluginId].Clone()
}

function Get-WorkerPluginUpdateIds {
    $script:WorkerPluginProfiles.Keys
}

function Get-WorkerPluginUpgradeMarkers {
    $script:WorkerPluginProfiles.Values | ForEach-Object { $_.Marker }
}

function Get-WorkerPluginIndex([string]$Root,[string]$PluginId) {
    $profile=Get-WorkerPluginUpdateProfile $PluginId
    $path=Get-WorkerChild $Root 'trusted-background-plugins.json'
    if ((Get-Item -LiteralPath $path).Length -gt 2MB) { throw '后台插件索引超限。' }
    $index=@(Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable)
    $entries=@($index | Where-Object { $_.id -ceq $PluginId })
    if ($entries.Count -ne 1) { throw '发行必须包含一个与更新通道匹配的后台插件。' }
    $entry=$entries[0]
    if ($entry.version -cnotmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$' -or
        $entry.directory -cne "$PluginId/$($entry.version)" -or $entry.files -isnot [Collections.IDictionary] -or
        -not $entry.files.Contains('plugin.json') -or -not $entry.files.Contains($profile.Assembly)) {
        throw '后台插件索引无效。'
    }
    return @{ Entry=$entry; Index=$index; Prefix="Plugins/$($entry.directory)/" }
}

function Test-WorkerPluginVersion([string]$Root,[string]$Prefix,[string]$Version,[string]$PluginId) {
    $profile=Get-WorkerPluginUpdateProfile $PluginId
    $path=Get-WorkerChild $Root ($Prefix+'plugin.json')
    if ((Get-Item -LiteralPath $path).Length -gt 64KB) { throw '雪球插件清单超限。' }
    $manifest=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    if ($manifest.id -cne $PluginId -or $manifest.version -cne $Version -or
        $manifest.hostContract -cne '2.0' -or $manifest.schemaVersion -ne $profile.Schema -or
        $manifest.backgroundEntry.assembly -cne $profile.Assembly -or $manifest.backgroundEntry.type -cne $profile.EntryType) {
        throw '后台插件身份、Worker 契约或数据结构与独立更新通道不兼容。'
    }
    if ($profile.MigrationType) {
        $migration=$manifest['storageMigrationEntry']
        if ($migration -isnot [Collections.IDictionary] -or $migration.assembly -cne $profile.Assembly -or $migration.type -cne $profile.MigrationType) {
            throw '国家队插件的存储维护入口与既有契约不一致。'
        }
    } elseif ($manifest.Contains('storageMigrationEntry')) {
        throw '此插件的独立更新通道不支持存储维护入口。'
    }
}

function Assert-WorkerPluginCandidate([string]$Program,[string]$CandidateRoot,$Previous,$Candidate,[string]$BaseHash,[string]$PluginId) {
    $profile=Get-WorkerPluginUpdateProfile $PluginId
    $markers=@(Get-WorkerPluginUpgradeMarkers)
    if ($Candidate.version -cne $Previous.version -or $Candidate.development -ne $false -or $Previous.development -ne $false -or
        $Candidate[$profile.Marker] -ne $BaseHash -or
        @($markers | Where-Object { $_ -ne $profile.Marker -and $Candidate.Contains($_) }).Count -gt 0 -or
        (Get-WorkerStorageMigrationSeconds $Candidate) -ne 0 -or (Get-WorkerStorageMigrationSeconds $Previous) -ne 0) {
        throw '后台插件独立更新需要指定的正式 Worker 基线，且不能执行数据迁移。'
    }
    $metadata=@('files')+$markers
    foreach ($key in (@($Candidate.Keys)+@($Previous.Keys) | Sort-Object -Unique)) {
        if ($key -in $metadata) { continue }
        if (-not $Candidate.Contains($key) -or -not $Previous.Contains($key) -or
            (ConvertTo-Json -InputObject $Candidate[$key] -Depth 12 -Compress) -cne
            (ConvertTo-Json -InputObject $Previous[$key] -Depth 12 -Compress)) {
            throw '插件独立更新不能更改 Worker 发行策略。'
        }
    }
    $old=Get-WorkerPluginIndex $Program $PluginId
    $new=Get-WorkerPluginIndex $CandidateRoot $PluginId
    if ([Version]$new.Entry.version -le [Version]$old.Entry.version) { throw '后台插件版本必须递增。' }
    Test-WorkerPluginVersion $Program $old.Prefix $old.Entry.version $PluginId
    Test-WorkerPluginVersion $CandidateRoot $new.Prefix $new.Entry.version $PluginId
    $otherOld=@($old.Index | Where-Object { $_.id -cne $PluginId })
    $otherNew=@($new.Index | Where-Object { $_.id -cne $PluginId })
    if ((ConvertTo-Json -InputObject $otherOld -Depth 12 -Compress) -cne (ConvertTo-Json -InputObject $otherNew -Depth 12 -Compress)) {
        throw '插件独立更新不能更改其他 Worker 插件。'
    }
    foreach ($key in (@($Candidate.files.Keys)+@($Previous.files.Keys) | Sort-Object -Unique)) {
        if ($key -ceq 'trusted-background-plugins.json') { continue }
        if ($key.StartsWith($old.Prefix,[StringComparison]::Ordinal)) {
            if ($Candidate.files.Contains($key)) { throw '候选仍包含旧插件文件。' }
            continue
        }
        if ($key.StartsWith($new.Prefix,[StringComparison]::Ordinal)) {
            $relative=$key.Substring($new.Prefix.Length)
            if (-not $new.Entry.files.Contains($relative) -or $new.Entry.files[$relative] -ne $Candidate.files[$key] -or
                $Previous.files.Contains($key)) { throw '后台插件索引与发行清单不一致。' }
            continue
        }
        if (-not $Candidate.files.Contains($key) -or -not $Previous.files.Contains($key) -or
            $Candidate.files[$key] -ne $Previous.files[$key]) { throw '插件独立更新不能更改其他 Worker 文件。' }
    }
    foreach ($relative in $new.Entry.files.Keys) {
        if (-not $Candidate.files.Contains($new.Prefix+$relative)) { throw '候选缺少后台插件文件。' }
    }
    return $new
}

function Merge-WorkerPluginDelta([string]$Program,[string]$DeltaRoot,[string]$Destination,[string]$PluginId) {
    $manifestPath=Get-WorkerChild $DeltaRoot 'release.json'
    if ((Get-Item -LiteralPath $manifestPath).Length -gt 2MB) { throw '插件独立发行清单超限。' }
    $expected=(Get-FileHash -LiteralPath $manifestPath).Hash
    $candidate=Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
    $baseHash=(Get-FileHash -LiteralPath (Get-WorkerChild $Program 'release.json')).Hash
    $previous=Test-WorkerPackage $Program -ExpectedManifestSha256 $baseHash
    $new=Assert-WorkerPluginCandidate $Program $DeltaRoot $previous $candidate $baseHash $PluginId
    foreach ($file in Get-WorkerFiles $DeltaRoot) {
        $relative=[IO.Path]::GetRelativePath($DeltaRoot,$file.FullName).Replace('\','/')
        if ($relative -cin @('release.json','trusted-background-plugins.json')) { continue }
        if (-not $relative.StartsWith($new.Prefix,[StringComparison]::Ordinal) -or -not $candidate.files.Contains($relative)) {
            throw '插件更新 ZIP 包含范围外的文件。'
        }
    }
    if (Test-Path -LiteralPath $Destination) { throw '候选程序目录必须不存在。' }
    $null=[IO.Directory]::CreateDirectory($Destination)
    foreach ($relative in $candidate.files.Keys) {
        $sourceRoot=if ($relative -ceq 'trusted-background-plugins.json' -or
            $relative.StartsWith($new.Prefix,[StringComparison]::Ordinal)) { $DeltaRoot } else { $Program }
        $target=Get-WorkerChild $Destination $relative
        $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath (Get-WorkerChild $sourceRoot $relative) -Destination $target
    }
    Copy-Item -LiteralPath $manifestPath -Destination (Get-WorkerChild $Destination 'release.json')
    $null=Test-WorkerPackage $Destination -ExpectedManifestSha256 $expected
    return [pscustomobject]@{ WorkerVersion=$candidate.version; PluginVersion=$new.Entry.version; ManifestSha256=$expected }
}
function Copy-WorkerPackage([string]$Source, [string]$Target, [string]$AclSource) {
    Assert-WorkerNoLinks $Target
    if (Test-Path -LiteralPath $Target) { throw '候选程序目录必须不存在。' }
    New-Item -ItemType Directory -Path $Target | Out-Null
    # 先采用既有受限程序ACL，再写文件；不能依赖ProgramFiles父目录默认继承。
    Set-Acl -LiteralPath $Target -AclObject (Get-Acl -LiteralPath $AclSource)
    foreach ($file in Get-WorkerFiles $Source) {
        $destination = Get-WorkerChild $Target ([IO.Path]::GetRelativePath($Source,$file.FullName))
        New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $destination
    }
}
function New-WorkerSnapshot([string]$Data, [hashtable]$Record) {
    $destination = Get-WorkerChild $Data ('maintenance/' + $Record.Id + '/snapshot')
    if (Test-Path -LiteralPath $destination) { throw '升级快照已存在，拒绝覆盖。' }
    $files = @(Get-WorkerFiles $Data -ExcludeMaintenance | Where-Object {
        $relative = [IO.Path]::GetRelativePath($Data,$_.FullName).Replace('\','/')
        $relative -notin @('owner.lock','maintenance.lock') -and -not $relative.StartsWith('maintenance/',[StringComparison]::OrdinalIgnoreCase)
    })
    if (-not ($files.Name -contains 'service-key.dpapi') -or -not ($files.Name -contains 'scheduler-config.db')) { throw '后台密钥或调度库缺失。' }
    $size = ($files | Measure-Object -Property Length -Sum).Sum
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($destination))
    if ($drive.AvailableFreeSpace -lt $size + 64MB) { throw '一致性备份所需磁盘空间不足。' }
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    $hashes = @{}
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($Data,$file.FullName).Replace('\','/')
        $target = Get-WorkerChild $destination $relative
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        $before = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        Copy-Item -LiteralPath $file.FullName -Destination $target
        if ($before -ne (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -or
            $before -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) { throw '快照复制期间源文件改变或副本损坏。' }
        $hashes[$relative] = $before
    }
    $manifest = Get-WorkerChild $Data ('maintenance/' + $Record.Id + '/snapshot.json')
    Write-WorkerJson $manifest @{ Format=1; ReleaseHash=$Record.PreviousReleaseHash; Files=$hashes }
    $Record.BackupManifestHash = (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash
    Test-WorkerSnapshot $Data $Record
}
function Test-WorkerSnapshot([string]$Data, [hashtable]$Record) {
    $root = Get-WorkerChild $Data ('maintenance/' + $Record.Id)
    $path = Get-WorkerChild $root 'snapshot.json'
    if ((Get-Item -LiteralPath $path).Length -gt 32MB -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $Record.BackupManifestHash) { throw '快照清单哈希不一致。' }
    $manifest = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json -AsHashtable
    if ($manifest.Format -ne 1 -or $manifest.ReleaseHash -ne $Record.PreviousReleaseHash -or
        $manifest.Files.Count -gt 100000 -or -not $manifest.Files.ContainsKey('service-key.dpapi') -or -not $manifest.Files.ContainsKey('scheduler-config.db')) { throw '快照清单无效。' }
    $snapshot = Get-WorkerChild $root 'snapshot'
    foreach ($relative in $manifest.Files.Keys) {
        if ((Get-FileHash -LiteralPath (Get-WorkerChild $snapshot $relative) -Algorithm SHA256).Hash -ne $manifest.Files[$relative]) { throw '快照文件缺失或哈希不一致。' }
    }
    if (@(Get-WorkerFiles $snapshot).Count -ne $manifest.Files.Count) { throw '快照包含未登记文件。' }
}
# 仅当持久快照存在时才允许证明“候选未写入新事实”。升级记录中的
# NewFactsPossible=false 只是程序状态，不能替代当前文件与停机快照的一致性。
function Assert-WorkerLiveDataMatchesSnapshot([string]$Data, [hashtable]$Record) {
    if (-not $Record.BackupManifestHash) { throw '缺少可核验快照，拒绝以文件一致性证明安全回退。' }
    Test-WorkerSnapshot $Data $Record
    $manifestPath = Get-WorkerChild $Data ('maintenance/' + $Record.Id + '/snapshot.json')
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json -AsHashtable
    # 与 New-WorkerSnapshot 保持完全相同的排除项；否则会把本次维护日志当作业务新事实。
    $actual = @(Get-WorkerFiles $Data -ExcludeMaintenance | Where-Object {
        $relative = [IO.Path]::GetRelativePath($Data, $_.FullName).Replace('\','/')
        $relative -notin @('owner.lock','maintenance.lock') -and
            -not $relative.StartsWith('maintenance/',[StringComparison]::OrdinalIgnoreCase)
    })
    if ($actual.Count -ne $manifest.Files.Count) { throw '活动数据文件数量与升级快照不一致，拒绝回退。' }
    foreach ($item in $actual) {
        $relative = [IO.Path]::GetRelativePath($Data,$item.FullName).Replace('\','/')
        if (-not $manifest.Files.ContainsKey($relative) -or
            (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -ne $manifest.Files[$relative]) {
            throw '活动数据与升级快照不一致，拒绝回退。'
        }
    }
}
function Get-WorkerUpgradePaths([string]$Program, [hashtable]$Record) {
    # 只接受已定义的布局和可信事务标识，日志不能指定任意移动路径。
    $id = [Guid]::ParseExact($Record.Id,'N').ToString('N')
    $parent = Split-Path ([IO.Path]::GetFullPath($Program)) -Parent
    $leaf = Split-Path $Program -Leaf
    if ($Record.ContainsKey('ProgramLayout') -and $null -ne $Record.ProgramLayout) {
        if ($Record.ProgramLayout -ne 1) { throw '未知的程序事务目录格式。' }
        $transaction = Get-WorkerChild $parent "Maintenance/$leaf/$id"
        return @{ Active=(Get-WorkerChild $parent $leaf); Stage=(Get-WorkerChild $transaction 'staged');
            Previous=(Get-WorkerChild $transaction 'previous'); Failed=(Get-WorkerChild $transaction 'failed') }
    }
    return @{ Active=(Get-WorkerChild $parent $leaf); Stage=(Get-WorkerChild $parent ($leaf+'.stage-'+$id));
        Previous=(Get-WorkerChild $parent ($leaf+'.previous-'+$id)); Failed=(Get-WorkerChild $parent ($leaf+'.failed-'+$id)) }
}
function Remove-WorkerOldProgramBackups([string]$Program, [hashtable]$Record) {
    if ($Record.Stage -ne 'Committed') { throw '只能清理已确认升级的旧程序备份。' }
    $paths = Get-WorkerUpgradePaths $Program $Record
    if ((Get-FileHash -LiteralPath (Get-WorkerChild $paths.Active 'release.json')).Hash -ne $Record.CandidateReleaseHash -or
        (Get-FileHash -LiteralPath (Get-WorkerChild $paths.Previous 'release.json')).Hash -ne $Record.PreviousReleaseHash) {
        throw '活动程序或应保留的程序备份未通过核对。'
    }
    $parent = [IO.Path]::GetDirectoryName($paths.Active)
    $pattern = '^' + [Regex]::Escape([IO.Path]::GetFileName($paths.Active)) + '\.previous-[0-9a-f]{32}$'
    foreach ($directory in Get-ChildItem -LiteralPath $parent -Directory -Force) {
        if ($directory.Name -notmatch $pattern -or $directory.FullName -eq $paths.Previous) { continue }
        try {
            $target = Get-WorkerChild $parent $directory.Name
            if ($target -ne $directory.FullName -or [IO.Path]::GetDirectoryName($target) -ne $parent -or
                $target -in @($paths.Active,$paths.Previous)) { throw '待清理目录超出程序备份范围。' }
            $manifest = Get-WorkerChild $target 'release.json'
            if ((Get-Item -LiteralPath $manifest).Length -gt 2MB) { throw '旧程序清单超限。' }
            $release = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json -AsHashtable
            $entry = 'CRS.Worker.Service.exe'
            if ($release.format -ne 1 -or $release.product -ne 'CRS.Worker.Service' -or
                $release.files -isnot [Collections.IDictionary] -or -not $release.files.Contains($entry) -or
                (Get-FileHash -LiteralPath (Get-WorkerChild $target $entry)).Hash -ne $release.files[$entry]) {
                throw '无法确认待清理目录是 Worker 的旧程序备份。'
            }
            # 删除前遍历同一已解析的目录，发现后代重解析点即保留整个备份。
            $null = @(Get-WorkerFiles $target)
            Remove-Item -LiteralPath $target -Recurse -Force
        } catch {
            Write-Warning "旧程序备份 $($directory.Name) 未清理：$($_.Exception.Message)"
        }
    }
}
function Switch-WorkerPackage([string]$Data, [string]$Program, [hashtable]$Record, [scriptblock]$Checkpoint=$null) {
    $paths = Get-WorkerUpgradePaths $Program $Record
    if ($Record.Stage -ne 'Staged') { throw '候选尚未完成备份与暂存。' }
    Test-WorkerSnapshot $Data $Record
    if ((Get-FileHash -LiteralPath (Get-WorkerChild $paths.Active 'release.json')).Hash -ne $Record.PreviousReleaseHash -or
        (Get-FileHash -LiteralPath (Get-WorkerChild $paths.Stage 'release.json')).Hash -ne $Record.CandidateReleaseHash -or
        (Test-Path -LiteralPath $paths.Previous)) { throw '切换前程序代次不一致。' }
    [IO.Directory]::Move($paths.Active,$paths.Previous)
    if($Checkpoint){$null=& $Checkpoint 'PreviousMoved'}
    [IO.Directory]::Move($paths.Stage,$paths.Active)
    if($Checkpoint){$null=& $Checkpoint 'CandidateMoved'}
    Set-WorkerUpgradeStage $Data $Record 'Switched'
}
function Restore-WorkerPrevious([string]$Data, [string]$Program, [hashtable]$Record, [scriptblock]$Checkpoint=$null) {
    if ($Record.NewFactsPossible) { throw '候选可能已写入新事实，禁止回退或覆盖旧数据库。' }
    # 备份完成后的回退必须确认当前原件仍与停机快照一致；
    # 文件遭删除、追加或篡改时保留现场，不切换代码代次。
    if ($Record.BackupManifestHash) { Assert-WorkerLiveDataMatchesSnapshot $Data $Record }
    $paths = Get-WorkerUpgradePaths $Program $Record
    # 回退改名中断后Failed目录可能已存在；核对指纹后继续，不覆盖或删除任何代次。
    if(Test-Path -LiteralPath $paths.Failed){
        if((Get-FileHash -LiteralPath (Get-WorkerChild $paths.Failed 'release.json')).Hash -ne $Record.CandidateReleaseHash){throw '失败候选代次不一致，保留现场。'}
    }
    if (Test-Path -LiteralPath $paths.Previous) {
        if ((Get-FileHash -LiteralPath (Get-WorkerChild $paths.Previous 'release.json')).Hash -ne $Record.PreviousReleaseHash) { throw '旧程序代次不一致。' }
        if(Test-Path -LiteralPath $paths.Active){
            if((Get-FileHash -LiteralPath (Get-WorkerChild $paths.Active 'release.json')).Hash -ne $Record.CandidateReleaseHash -or
                (Test-Path -LiteralPath $paths.Failed)){throw '活动代次不一致或候选位置冲突，保留现场。'}
        }
        Set-WorkerUpgradeStage $Data $Record 'RollingBack'
        if (Test-Path -LiteralPath $paths.Active) {
            [IO.Directory]::Move($paths.Active,$paths.Failed)
            if($Checkpoint){$null=& $Checkpoint 'RollbackCandidateMoved'}
        }
        [IO.Directory]::Move($paths.Previous,$paths.Active)
        if($Checkpoint){$null=& $Checkpoint 'RollbackPreviousMoved'}
    }
    if ((Get-FileHash -LiteralPath (Get-WorkerChild $paths.Active 'release.json')).Hash -ne $Record.PreviousReleaseHash) { throw '恢复后的程序不是原代次。' }
    # 只恢复程序，不复制旧库：停止服务后的数据从未被候选打开；不覆盖任何现有事实。
    Set-WorkerUpgradeStage $Data $Record 'RolledBack'
}
Export-ModuleMember -Function *-Worker*
