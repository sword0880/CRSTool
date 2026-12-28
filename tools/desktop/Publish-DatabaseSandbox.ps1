#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PostgresArchive,[Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
# 独立工具使用专用依赖和输出目录，桌面与正式 Worker 均不装载测试仓储。
$archive=(Get-Item -LiteralPath $PostgresArchive).FullName
if((Get-FileHash -LiteralPath $archive).Hash -ne 'BEBADBE868ED53ADB1C12033A381E41005915205EA9FEDAA2349F5467FA7016B'){
    throw '需要经核验的 Zonky embedded-postgres-binaries-windows-amd64 17.12.0。'
}
$target=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path -LiteralPath $target){throw '需要新的输出目录。'}
$project=Join-Path $PSScriptRoot '../CRS.DatabaseSandbox/CRS.DatabaseSandbox.csproj'
$work=[IO.Directory]::CreateTempSubdirectory('crs-sandbox-publish-').FullName
dotnet publish $project -c Release -o $target -m:1 --artifacts-path $work -p:RestoreLockedMode=true -p:DebugType=None -p:DebugSymbols=false
if($LASTEXITCODE){throw '隔离组件构建失败。'}
$pg=New-Item -ItemType Directory -Path (Join-Path $target 'postgres')
$txz=Join-Path $work 'pg.txz'
$zip=[IO.Compression.ZipFile]::OpenRead($archive)
try{ [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('postgres-windows-x86_64.txz'),$txz) }
finally{$zip.Dispose()}
& "$env:SystemRoot/System32/tar.exe" -xf $txz -C $pg.FullName
if($LASTEXITCODE){throw 'PostgreSQL 解包失败。'}
foreach($required in 'postgres/bin/pg_ctl.exe','postgres/bin/initdb.exe','postgres/bin/postgres.exe','ibkr_activity.xml','CRS.DatabaseSandbox.exe','CRS.Storage.Native.dll','CRS.Plugins.NationalTeam.Jobs.dll','CRS.Plugins.XueqiuWatch.Jobs.dll'){
    if(!(Test-Path -LiteralPath (Join-Path $target $required) -PathType Leaf)){throw "缺少 $required"}
}
Write-Output "隔离测试组件构建完成 $target"
