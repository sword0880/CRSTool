$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security.Cryptography.Pkcs

$stage = Join-Path $env:RUNNER_TEMP ('desktop-update-verification-' + [Guid]::NewGuid().ToString('N'))
$stage = [IO.Directory]::CreateDirectory($stage).FullName
$rsa = [Security.Cryptography.RSA]::Create(2048)
$cert = $null
try {
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Desktop Update Test', $rsa,
        [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddMinutes(5))
    $pin = $cert.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256)
    $bytes = [Text.Encoding]::ASCII.GetBytes(('1' * 64) + "  CRS.Desktop.Wpf-1.1.0-win-x64.zip" + [char]10)
    $manifest = Join-Path $stage 'SHA256SUMS.txt'
    [IO.File]::WriteAllBytes($manifest, $bytes)
    $cms = [Security.Cryptography.Pkcs.SignedCms]::new([Security.Cryptography.Pkcs.ContentInfo]::new($bytes), $true)
    $signer = [Security.Cryptography.Pkcs.CmsSigner]::new($cert)
    $signer.IncludeOption = 'EndCertOnly'
    $cms.ComputeSignature($signer, $true)
    [IO.File]::WriteAllBytes((Join-Path $stage 'SHA256SUMS.txt.p7s'), $cms.Encode())

    $script = Get-Content (Join-Path $PSScriptRoot '../tools/desktop/Verify-DownloadedDesktopUpdate.ps1') -Raw
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
    $windowsPowerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell/v1.0/powershell.exe'
    $env:CRS_UPDATE_MODE = 'manifest'
    $env:CRS_UPDATE_DIRECTORY = $stage
    $env:CRS_UPDATE_PUBLISHER = $pin
    & $windowsPowerShell -NoProfile -NonInteractive -EncodedCommand $encoded
    if ($LASTEXITCODE -ne 0) { throw 'The updater rejected a valid manifest.' }

    $env:CRS_UPDATE_PUBLISHER = '0' * 64
    & $windowsPowerShell -NoProfile -NonInteractive -EncodedCommand $encoded 2>$null
    if ($LASTEXITCODE -eq 0) { throw 'The updater accepted a different signer pin.' }

    $env:CRS_UPDATE_PUBLISHER = $pin
    $bytes[0] = [byte][char]'2'
    [IO.File]::WriteAllBytes($manifest, $bytes)
    & $windowsPowerShell -NoProfile -NonInteractive -EncodedCommand $encoded 2>$null
    if ($LASTEXITCODE -eq 0) { throw 'The updater accepted a modified signed manifest.' }
    Write-Output 'Windows PowerShell accepted the signed manifest and rejected a changed publisher or manifest.'
} finally {
    if ($cert) { $cert.Dispose() }
    $rsa.Dispose()
    [IO.Directory]::Delete($stage, $true)
}

# The last verifier invocation is expected to reject the modified manifest.
exit 0
