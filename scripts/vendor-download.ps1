function Get-Sha256([string] $Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-VendorFileMatches {
    param(
        [string] $Name, [long] $Length, [string] $Sha256, [string] $Path, [string] $Origin,
        [switch] $SpeechArchive
    )

    $refusal = if ($SpeechArchive) { 'Not unpacking it.' } else { 'Not using it.' }
    $item = Get-Item -LiteralPath $Path
    if ($item.Length -ne $Length) {
        $pin = if ($SpeechArchive) { 'the pinned archive is' } else { 'the pin is' }
        $asset = if ($SpeechArchive) { 'archive' } else { 'file' }
        throw ("{0} ({1}) is {2:N0} bytes; {3} {4:N0}. {5} " +
               "A few KB is usually an error page saved under the {6}'s name.") -f `
               $Name, $Origin, $item.Length, $pin, $Length, $refusal, $asset
    }

    $actual = Get-Sha256 -Path $Path
    if ($actual -ne $Sha256) {
        $download = if ($SpeechArchive) { 'the archive; if it was downloaded by this script' }
                    else { 'it; if this script downloaded it' }
        throw ("{0} ({1}) hashes to`n  {2}`nbut the pin is`n  {3}`n{4} If the file " +
               "was placed by hand, delete it and let this script download {5}, the release asset has changed under the tag and " +
               "docs/NATIVE-BINARIES.md needs a new row before anything else happens.") -f `
               $Name, $Origin, $actual, $Sha256, $refusal, $download
    }
}

# Verify downloads under the temporary name before publishing them to the archive cache.
function Get-PinnedVendorFile {
    param(
        [string] $Directory, [string] $Name, [long] $Length, [string] $Sha256, [string] $Url,
        [switch] $SpeechArchive
    )

    $target = Join-Path $Directory $Name
    Write-Host ("{0,-14} {1}" -f 'archive', $Name)

    if (Test-Path -LiteralPath $target) {
        Assert-VendorFileMatches $Name $Length $Sha256 $target 'already on disk' -SpeechArchive:$SpeechArchive
        Write-Host ("{0,-14} already in {1}" -f 'source', $Directory)
    }
    else {
        New-Item -ItemType Directory -Path $Directory -Force | Out-Null
        $partial = "$target.partial"
        Write-Host ("{0,-14} {1}" -f 'source', $Url)
        Write-Host ("{0,-14} {1:N1} MB" -f 'downloading', ($Length / 1MB))

        $attempt = 0
        $started = Get-Date
        while ($true) {
            $attempt++
            try {
                if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force }
                Invoke-WebRequest -Uri $Url -OutFile $partial -MaximumRedirection 5
                break
            }
            catch {
                if ($attempt -ge 3) { throw "Download of $Url failed on attempt ${attempt}: $_" }
                Write-Host ("{0,-14} attempt {1} failed ({2}); retrying" -f 'download', $attempt, $_.Exception.Message) -ForegroundColor Yellow
                Start-Sleep -Seconds (5 * $attempt)
            }
        }
        $elapsed = (Get-Date) - $started
        Write-Host ("{0,-14} {1:N1} s" -f 'took', $elapsed.TotalSeconds)

        Assert-VendorFileMatches $Name $Length $Sha256 $partial 'just downloaded' -SpeechArchive:$SpeechArchive
        Move-Item -LiteralPath $partial -Destination $target -Force
    }

    $size = $Length
    if ($SpeechArchive) {
        $item = Get-Item -LiteralPath $target
        $size = $item.Length
    }
    Write-Host ("{0,-14} {1:N0} bytes" -f 'size', $size)
    Write-Host ("{0,-14} {1}  matches the pin" -f 'sha-256', $Sha256) -ForegroundColor Green
    if ($SpeechArchive) { return $item.FullName }
    return (Get-Item -LiteralPath $target).FullName
}
