#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][string]$Tag,
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$Commit,
    [Parameter(Mandatory)][string]$Title,
    [Parameter(Mandatory)][string]$Notes,
    [Parameter(Mandatory)][ValidateSet('draft','publish')][string]$Mode,
    [switch]$Latest
)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'Test-ReleaseAssetChecksums.ps1') -ReleaseDirectory $ReleaseDirectory
$assets = @(Get-ChildItem -LiteralPath $ReleaseDirectory -File | Sort-Object Name | Select-Object -ExpandProperty FullName)
$notesFile = New-TemporaryFile
try {
    # Passing multiline Markdown directly via --notes is unreliable with native Windows argument handling.
    # Keep the notes outside the checksummed asset directory; upload only verified assets.
    Set-Content -LiteralPath $notesFile.FullName -Value $Notes -Encoding utf8 -NoNewline
    # Pipeline output from if collapses a one-item array into a string. Splatting
    # that string passes individual characters (including '-') to the native CLI.
    $modeArguments = @(if ($Mode -eq 'draft') { '--draft' } elseif ($Latest) { '--latest' } else { '--latest=false' })
    gh release create $Tag @assets --repo $Repository --target $Commit --title $Title --notes-file $notesFile.FullName @modeArguments
    if ($LASTEXITCODE -ne 0) {
        throw "GitHub release creation failed for '$Tag' (gh exit $LASTEXITCODE). See CLI error above. Verified candidate remains available in the workflow artifact."
    }
} finally {
    Remove-Item -LiteralPath $notesFile.FullName -Force
}
