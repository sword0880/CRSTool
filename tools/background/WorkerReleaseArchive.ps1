function Expand-VerifiedArchive([string]$Path, [string]$Destination, [string]$ExpectedHash) {
    # Hash and extract from the same open stream, including when the ZIP comes from removable media.
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
    try {
        if ($stream.Length -gt 256MB) { throw 'The Worker ZIP exceeds 256 MB.' }
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
        if ($hash -ne $ExpectedHash) { throw 'The Worker ZIP SHA-256 does not match.' }
        $stream.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($stream, 'Read', $true)
        try {
            if ($zip.Entries.Count -gt 10000) { throw 'The Worker ZIP contains more than 10,000 entries.' }
            $targets = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $buffer = [byte[]]::new(65536)
            $size = 0L
            foreach ($entry in $zip.Entries) {
                $relative = $entry.FullName.TrimEnd('/')
                $target = Get-WorkerChild $Destination $relative
                foreach ($part in $relative.Replace('\','/').Split('/')) {
                    if ($part.EndsWith('.') -or $part.EndsWith(' ') -or
                        $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
                        $part -match '^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)') {
                        throw 'The Worker ZIP contains an invalid Windows path.'
                    }
                }
                if (-not $targets.Add($target)) { throw 'The Worker ZIP contains duplicate paths.' }
                $size += $entry.Length
                if ($size -gt 1GB) { throw 'The expanded Worker ZIP exceeds 1 GB.' }
                if ($entry.FullName.EndsWith('/')) {
                    if ($entry.Length -ne 0) { throw 'A Worker ZIP directory entry contains data.' }
                    $null = [IO.Directory]::CreateDirectory($target)
                    continue
                }
                $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                $inputStream = $entry.Open()
                try {
                    $output = [IO.File]::Open($target, 'CreateNew', 'Write', 'None')
                    try {
                        $written = 0L
                        while (($read = $inputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                            $written += $read
                            if ($written -gt $entry.Length) { throw 'A Worker ZIP entry exceeds its declared size.' }
                            $output.Write($buffer, 0, $read)
                        }
                        if ($written -ne $entry.Length) { throw 'A Worker ZIP entry is incomplete.' }
                    } finally { $output.Dispose() }
                } finally { $inputStream.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}
