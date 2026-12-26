#Requires -Version 7.4
#Requires -RunAsAdministrator
param([string]$OutputDirectory = 'artifacts/desktop-rollback')
$ErrorActionPreference='Stop'
$repo = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw '请为演练选择新的输出目录。' }
$targets = Join-Path $PSScriptRoot 'fixtures/DesktopRecovery/Recovery.targets'
$props = Join-Path $PSScriptRoot 'fixtures/DesktopRecovery/Recovery.props'
$project = Join-Path $repo 'src/Desktop/CRS.Desktop.Wpf'
# 须先构建 Release。只在当前应用引入测试入口，引用程序集使用正常产物。
foreach ($version in '7.8.1','7.8.2','7.8.3') {
    $dir = Join-Path $output $version
    dotnet build $project -c Release --no-restore --no-dependencies "-p:ExerciseRoot=$output" "-p:DirectoryBuildPropsPath=$props" -p:SyncDevelopmentPlugins=false "-p:Version=$version" "-p:CustomAfterMicrosoftCommonTargets=$targets"
    if ($LASTEXITCODE -ne 0) { throw "桌面演练版本 $version 编译失败。" }
    # 演练仅运行 Windows x64 桌面，跳过跨平台原生库和调试符号，避免三次安装无关大文件。
    $archive = [IO.Compression.ZipFile]::Open("$dir.zip", 'Create')
    try {
        foreach ($file in Get-ChildItem -LiteralPath $dir -Recurse -File) {
            $relative = [IO.Path]::GetRelativePath($dir, $file.FullName).Replace('\','/')
            if ($relative -match '\.pdb$|^runtimes/(?!win(-x64)?/)') { continue }
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $relative, 'Fastest')
        }
    } finally { $archive.Dispose() }
}
dotnet run --project (Join-Path $PSScriptRoot 'CRS.Tests.DesktopInstaller') -c Release --no-restore -- --wpf-recovery $output
if ($LASTEXITCODE -ne 0) { throw '多版本桌面回退演练失败。' }
