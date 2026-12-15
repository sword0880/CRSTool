$ErrorActionPreference = 'Stop'

function Test-Publisher($Certificate) {
    if ($null -eq $Certificate) { return $false }
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        $digest = [BitConverter]::ToString($sha256.ComputeHash($Certificate.RawData)).Replace('-', '')
        return $digest -eq $env:CRS_UPDATE_PUBLISHER
    } finally {
        $sha256.Dispose()
    }
}

$directory = $env:CRS_UPDATE_DIRECTORY
$executable = Join-Path $directory 'CRS.Desktop.Wpf.exe'
switch ($env:CRS_UPDATE_MODE) {
    'manifest' {
        Add-Type -AssemblyName System.Security
        $bytes = [IO.File]::ReadAllBytes((Join-Path $directory 'SHA256SUMS.txt'))
        $content = [Security.Cryptography.Pkcs.ContentInfo]::new($bytes)
        $cms = [Security.Cryptography.Pkcs.SignedCms]::new($content, $true)
        $cms.Decode([IO.File]::ReadAllBytes((Join-Path $directory 'SHA256SUMS.txt.p7s')))
        # Match the independently provisioned pin. Windows validates the same leaf's
        # trusted code-signing chain on the extracted executable in the next step.
        $cms.CheckSignature($true)
        if ($cms.SignerInfos.Count -ne 1 -or !(Test-Publisher $cms.SignerInfos[0].Certificate)) {
            throw 'The checksum signer does not match the configured publisher.'
        }
    }
    'executable' {
        $signature = Get-AuthenticodeSignature -LiteralPath $executable
        if ($signature.Status -ne 'Valid' -or !(Test-Publisher $signature.SignerCertificate)) {
            throw 'The executable does not have a trusted signature from the configured publisher.'
        }
    }
    'shortcut' {
        $programs = $env:CRS_UPDATE_PROGRAMS
        $shortcutPath = Join-Path $programs '小财牛 (CRSTool).lnk'
        $temporaryPath = Join-Path $programs ([Guid]::NewGuid().ToString('N') + '.lnk')
        try {
            $shell = New-Object -ComObject WScript.Shell
            if ([IO.File]::Exists($shortcutPath)) {
                $currentTarget = $shell.CreateShortcut($shortcutPath).TargetPath
                $currentAssembly = [IO.Path]::ChangeExtension($currentTarget, '.dll')
                $current = $null
                if ([IO.File]::Exists($currentAssembly) -and [Version]::TryParse(
                    ([string][Diagnostics.FileVersionInfo]::GetVersionInfo($currentAssembly).ProductVersion).Split('+')[0], [ref]$current)) {
                    $next = [Version]([Diagnostics.FileVersionInfo]::GetVersionInfo([IO.Path]::ChangeExtension($executable, '.dll')).ProductVersion.Split('+')[0])
                    if ($current -gt $next) { throw '开始菜单已指向较新版本，已取消切换。' }
                }
            }
            $shortcut = $shell.CreateShortcut($temporaryPath)
            $shortcut.TargetPath = $executable
            $shortcut.WorkingDirectory = $directory
            $shortcut.Save()
            if ([IO.File]::Exists($shortcutPath)) {
                [IO.File]::Replace($temporaryPath, $shortcutPath, [NullString]::Value)
            } else {
                [IO.File]::Move($temporaryPath, $shortcutPath)
            }
        } finally {
            if ([IO.File]::Exists($temporaryPath)) { [IO.File]::Delete($temporaryPath) }
        }
    }
    default { throw 'Unknown desktop update operation.' }
}
