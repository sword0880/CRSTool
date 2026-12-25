#Requires -Version 7.4
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot '../tools/release/WindowsPayload.psm1') -Force
$work=[IO.Directory]::CreateTempSubdirectory('crs-payload-')
try {
    $stage=Join-Path $work.FullName 'stage'
    $symbols=Join-Path $work.FullName 'symbols'
    foreach ($name in 'runtimes/win/lib/net10.0/example.dll','runtimes/win-x64/native/e_sqlcipher.dll',
        'runtimes/win-arm64/native/extra.dll','runtimes/linux-x64/native/lib.so','runtimes/osx-arm64/native/lib.dylib',
        'runtimes/browser-wasm/native/lib.a','runtimes/win-x64/native/thirdparty.pdb') {
        $path=Join-Path $stage $name
        $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        [IO.File]::WriteAllText($path,'fixture')
    }
    Select-CrsWindowsPayload $stage 'fixture' $symbols
    if (@(Get-ChildItem $stage -Recurse -File).Count -ne 2 -or
        !(Test-Path -LiteralPath (Join-Path $stage 'runtimes/win/lib/net10.0/example.dll')) -or
        !(Test-Path -LiteralPath (Join-Path $stage 'runtimes/win-x64/native/e_sqlcipher.dll')) -or
        !(Get-ChildItem $symbols -Recurse -Filter 'thirdparty.pdb')) { throw '平台选择或符号分离不正确。' }
    foreach ($bad in 'bad.so.3.1','bad.dylib','bad.pdb','hidden.dll','hidden.exe') {
        $file=Join-Path $stage $bad
        $bytes=if($bad -eq 'hidden.dll'){'7F454C46'}elseif($bad -eq 'hidden.exe'){'CFFAEDFE'}else{'01020304'}
        [IO.File]::WriteAllBytes($file,[Convert]::FromHexString($bytes))
        $blocked=$false
        try { Assert-CrsWindowsPayload $stage 'fixture' } catch { $blocked=$_.Exception.Message.Contains($bad) }
        if (!$blocked) { throw "未拒绝 $bad" }
        Remove-Item -LiteralPath $file
    }
    'PASS Windows RID、通用托管库、插件原生路径、PDB 归档、非目标二进制检测。'
} finally {
    $absolute=[IO.Path]::GetFullPath($work.FullName)
    if ([IO.Path]::GetDirectoryName($absolute) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        $work.Name.StartsWith('crs-payload-')) { Remove-Item -LiteralPath $absolute -Recurse -Force }
}
