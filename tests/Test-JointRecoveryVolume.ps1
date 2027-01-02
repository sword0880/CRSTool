#Requires -RunAsAdministrator
# 只在本次新建的虚拟磁盘中运行合成验收。无外部磁盘、路径或盘符参数。
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$background = Join-Path $PSScriptRoot 'CRS.Tests.Background/bin/Release/net10.0-windows/CRS.Tests.Background.dll'
$verification = Join-Path $PSScriptRoot 'CRS.Tests.Verification/bin/Release/net10.0-windows/CRS.Tests.Verification.dll'
if (!(Test-Path -LiteralPath $background -PathType Leaf) -or !(Test-Path -LiteralPath $verification -PathType Leaf)) {
    throw '需要先生成两个 Release 验收程序。'
}
$id = [guid]::NewGuid().ToString('N')
$label = 'CRS' + $id.Substring(0,20)
$work = (New-Item -ItemType Directory -Path (Join-Path $repo "artifacts/joint-volume-$id")).FullName
$image = Join-Path $work 'scratch.vhd'
$definition = Join-Path $work 'create.txt'
if ($image -notmatch '^[A-Za-z]:\\[ -~]+$' -or (Test-Path -LiteralPath $image) -or
    [IO.DriveInfo]::new([IO.Path]::GetPathRoot($image)).AvailableFreeSpace -lt 2GB) { throw '镜像路径或主机空间不符合要求。' }
# DiskPart 只创建新镜像。分区始终使用该镜像返回的对象，不接受磁盘号或手选盘符。
"create vdisk file=""$image"" maximum=192 type=expandable" | Set-Content -LiteralPath $definition -Encoding ascii
& "$env:SystemRoot/System32/diskpart.exe" /s $definition
if ($LASTEXITCODE -ne 0) { throw '未能新建虚拟磁盘。' }
Mount-DiskImage -ImagePath $image -NoDriveLetter | Out-Null
try {
    $disk = @(Get-DiskImage -ImagePath $image | Get-Disk)
    if ($disk.Count -ne 1 -or $disk[0].BusType -ne 'File Backed Virtual' -or $disk[0].IsSystem -or
        $disk[0].IsBoot -or $disk[0].Size -gt 192MB -or $disk[0].Size -lt 180MB -or
        $disk[0].PartitionStyle -ne 'RAW' -or $disk[0].NumberOfPartitions -ne 0) { throw '未确认新建的空白虚拟磁盘。' }
    $ready = Initialize-Disk -InputObject $disk[0] -PartitionStyle MBR -PassThru
    $part = New-Partition -InputObject $ready -UseMaximumSize
    $check = @(Get-DiskImage -ImagePath $image | Get-Disk | Get-Partition)
    if ($check.Count -ne 1 -or $check[0].ObjectId -ne $part.ObjectId -or $part.Size -gt 192MB -or
        $part.IsBoot -or $part.IsSystem -or $part.DiskNumber -ne $disk[0].Number) { throw '新建分区归属不符。' }
    Format-Volume -Partition $part -FileSystem NTFS -NewFileSystemLabel $label -Confirm:$false | Out-Null
    $letter = 90..68 | ForEach-Object { [char]$_ } | Where-Object { !(Get-PSDrive -Name $_ -ErrorAction SilentlyContinue) } | Select-Object -First 1
    if (!$letter) { throw '无空闲盘符。' }
    Add-PartitionAccessPath -InputObject $part -AccessPath ("${letter}:\")
    for ($n=0; $n -lt 12; $n++) {
        $volume = @(Get-DiskImage -ImagePath $image | Get-Disk | Get-Partition | Get-Volume)
        if ($volume.Count -eq 1 -and $volume[0].DriveLetter -eq $letter -and $volume[0].FileSystemLabel -ceq $label) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($volume.Count -ne 1 -or $volume[0].FileSystemLabel -cne $label -or $volume[0].Size -gt 192MB -or
        $volume[0].DriveLetter -ne $letter) { throw '未确认独立测试卷。' }
    $tempRoot = [string]$volume[0].DriveLetter + ':\'
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.UseShellExecute = $false
    $start.Environment['TEMP'] = $tempRoot
    $start.Environment['TMP'] = $tempRoot
    foreach ($arg in $background,'--joint-recovery-volume',$id) { $start.ArgumentList.Add($arg) }
    $child = [Diagnostics.Process]::Start($start)
    try {
        $child.WaitForExit()
        if ($child.ExitCode -ne 0) { throw "联合恢复磁盘满验收失败，退出码 $($child.ExitCode)。" }
    } finally { $child.Dispose() }
} finally {
    Dismount-DiskImage -ImagePath $image | Out-Null
    if ((Get-DiskImage -ImagePath $image).Attached) { throw '测试镜像仍挂载。' }
    Remove-Item -LiteralPath $image
}
Write-Host 'PASS 联合恢复测试镜像已卸载并回收。'
