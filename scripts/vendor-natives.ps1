<#
.SYNOPSIS
    Stage the pinned Windows x64 transcribe.cpp modules for Cohere Transcribe 2.
.DESCRIPTION
    CPU and Vulkan share one upstream archive. CUDA has its own build and needs the
    redistributable cuBLAS and CUDA runtime DLLs. All downloads are checked against the
    byte counts and SHA-256 digests in docs/NATIVE-BINARIES.md before extraction.
.EXAMPLE
    ./scripts/vendor-natives.ps1 -Backends cpu,vulkan,cuda
#>

[CmdletBinding()]
param(
    # Which backends to vendor. cpu and vulkan are what every build ships; cuda is opt-in.
    [ValidateSet('cpu', 'vulkan', 'cuda')]
    [string[]] $Backends = @('cpu', 'vulkan'),

    # Where downloaded archives are kept, and where existing ones are looked for first. Defaults
    # to native/archives/, which .gitignore already covers and the build's glob does not touch.
    [string] $ArchiveDirectory,

    # The native/ root to unpack into. Defaults to the repository's, which is what
    # build/NativeAssets.targets copies from.
    [string] $NativeRoot,

    # Overwrite files already present in the backend directory, and remove libraries and programs that
    # the pinned release does not carry, instead of refusing on a mismatch.
    [switch] $Force
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
if (-not $ArchiveDirectory) { $ArchiveDirectory = Join-Path $repo 'native/archives' }
if (-not $NativeRoot)       { $NativeRoot = Join-Path $repo 'native' }
$rid = 'win-x64'

# A progress bar is useful for a 553 MB cudart download at a desk and noise in a CI log.
if ($env:GITHUB_ACTIONS -or $env:CI) { $ProgressPreference = 'SilentlyContinue' }

$release = '0.6.0'
$releaseUrl = "https://github.com/handy-computer/transcribe.cpp/releases/download/v$release"
$redist = 'https://developer.download.nvidia.com/compute/cuda/redist'
$documentation = Get-Content -LiteralPath (Join-Path $repo 'docs/NATIVE-BINARIES.md') -Raw

function New-Archive {
    param([string] $Url, [long] $Length, [string] $Sha256)
    if (-not $documentation.Contains($Sha256)) { throw "No documented digest for $Url" }
    [PSCustomObject]@{ Name = $Url.Split('/')[-1]; Url = $Url; Length = $Length; Sha256 = $Sha256; Path = $null }
}

$standard = New-Archive "$releaseUrl/transcribe-native-$release-windows-x86_64-cpu-vulkan.tar.gz" 18044508 `
    'd30604227513b5b6545544940806379b5d4e2349efd47265d4db6611cdab453f'
$cuda = New-Archive "$releaseUrl/transcribe-native-$release-windows-x86_64-cuda.tar.gz" 260549781 `
    '6478edc9fba3c0be3b7c8b53a657624175b61a10acbc3680ec4507f70f855246'
$cudart = New-Archive "$redist/cuda_cudart/windows-x86_64/cuda_cudart-windows-x86_64-12.9.79-archive.zip" 3521238 `
    '179e9c43b0735ffe67207b3da556eb5a0c50f3047961882b7657d3b822d34ef8'
$cublas = New-Archive "$redist/libcublas/windows-x86_64/libcublas-windows-x86_64-12.9.1.4-archive.zip" 549755186 `
    'd534d98b0b453a98914dbf3adf47d7e84b55037abf02f87466439e1dcef581ed'

function Get-Sha256 {
    param([string] $Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

# Byte count first, then digest. Returns nothing; throws with both values on a mismatch, because
# the caller has nothing useful to do with a wrong archive except show the reader what it got.
function Assert-ArchiveMatches {
    param([PSCustomObject] $Archive, [string] $Path, [string] $Origin)

    $item = Get-Item -LiteralPath $Path
    if ($item.Length -ne $Archive.Length) {
        throw ("{0} ({1}) is {2:N0} bytes; the pinned archive is {3:N0}. Not unpacking it. " +
               "A few KB is usually an error page saved under the archive's name.") -f `
               $Archive.Name, $Origin, $item.Length, $Archive.Length
    }

    $actual = Get-Sha256 -Path $Path
    if ($actual -ne $Archive.Sha256) {
        throw ("{0} ({1}) hashes to`n  {2}`nbut the pin is`n  {3}`nNot unpacking it. If the file " +
               "was placed by hand, delete it and let this script download the archive; if it was " +
               "downloaded by this script, the release asset has changed under the tag and " +
               "docs/NATIVE-BINARIES.md needs a new row before anything else happens.") -f `
               $Archive.Name, $Origin, $actual, $Archive.Sha256
    }
}

# Finds the archive on disk or downloads it, verifies either way, and fills in .Path.
function Resolve-Archive {
    param([PSCustomObject] $Archive)

    $target = Join-Path $ArchiveDirectory $Archive.Name
    Write-Host ("{0,-14} {1}" -f 'archive', $Archive.Name)

    if (Test-Path -LiteralPath $target) {
        Assert-ArchiveMatches -Archive $Archive -Path $target -Origin 'already on disk'
        Write-Host ("{0,-14} already in {1}" -f 'source', $ArchiveDirectory)
    }
    else {
        New-Item -ItemType Directory -Path $ArchiveDirectory -Force | Out-Null
        $url = $Archive.Url
        $partial = "$target.partial"

        Write-Host ("{0,-14} {1}" -f 'source', $url)
        Write-Host ("{0,-14} {1:N1} MB" -f 'downloading', ($Archive.Length / 1MB))

        # Three attempts, because a release-asset redirect that times out once is the most common
        # way a CI job fails for a reason that has nothing to do with the code. Anything still
        # failing after three is reported with the last error.
        $attempt = 0
        $started = Get-Date
        while ($true) {
            $attempt++
            try {
                if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force }
                Invoke-WebRequest -Uri $url -OutFile $partial -MaximumRedirection 5
                break
            }
            catch {
                if ($attempt -ge 3) { throw "Download of $url failed on attempt ${attempt}: $_" }
                Write-Host ("{0,-14} attempt {1} failed ({2}); retrying" -f 'download', $attempt, $_.Exception.Message) -ForegroundColor Yellow
                Start-Sleep -Seconds (5 * $attempt)
            }
        }
        $elapsed = (Get-Date) - $started
        Write-Host ("{0,-14} {1:N1} s" -f 'took', $elapsed.TotalSeconds)

        # Verify under the temporary name, so a file with the real name has always been checked.
        Assert-ArchiveMatches -Archive $Archive -Path $partial -Origin 'just downloaded'
        Move-Item -LiteralPath $partial -Destination $target -Force
    }

    $item = Get-Item -LiteralPath $target
    Write-Host ("{0,-14} {1:N0} bytes" -f 'size', $item.Length)
    Write-Host ("{0,-14} {1}  matches the pin" -f 'sha-256', $Archive.Sha256) -ForegroundColor Green

    $Archive.Path = $item.FullName
}

function Expand-CudaRuntime {
    param($Archive, [string] $Target, [string[]] $Names, [string] $Notice)
    $zip = [IO.Compression.ZipFile]::OpenRead($Archive.Path)
    try {
        foreach ($name in ($Names + 'LICENSE')) {
            $entries = @($zip.Entries | Where-Object Name -eq $name)
            if ($entries.Count -ne 1) { throw "Expected one $name in $($Archive.Name)" }
            $file = if ($name -eq 'LICENSE') { $Notice } else { $name }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[0], (Join-Path $Target $file))
        }
    }
    finally { $zip.Dispose() }
}

function Install-Modules {
    param($Archive, [string] $Lane, [string] $Folder)
    Resolve-Archive $Archive
    $stage = [IO.Directory]::CreateTempSubdirectory('uindosill-asr-')
    try {
        $inputFile = [IO.File]::OpenRead($Archive.Path)
        try {
            $gzip = [IO.Compression.GZipStream]::new($inputFile, [IO.Compression.CompressionMode]::Decompress)
            try { [System.Formats.Tar.TarFile]::ExtractToDirectory($gzip, $stage.FullName, $false) }
            finally { $gzip.Dispose() }
        }
        finally { $inputFile.Dispose() }

        $root = Join-Path $stage.FullName "transcribe-native-windows-x86_64-$Lane"
        $contract = Get-Content -LiteralPath (Join-Path $root 'contract.json') -Raw | ConvertFrom-Json
        if ($contract.version -ne $release -or $contract.header_hash -ne 'bbf5386cbd965136') {
            throw "Unexpected transcribe.cpp contract in $($Archive.Name)"
        }

        # Keep every upstream licence, including ggml, miniz and Silero. The two archives
        # use different directory layouts, normalised here for the publish checks.
        foreach ($name in 'ggml', 'miniz', 'silero_vad') {
            $relative = if ($Lane -eq 'cuda') { "LICENSE-$name" }
                        elseif ($name -eq 'ggml') { 'ggml/LICENSE' }
                        else { "src/third_party/$name/LICENSE" }
            Copy-Item -LiteralPath (Join-Path $root "licenses/$relative") -Destination (Join-Path $root "$name-LICENSE.txt")
        }
        Copy-Item -LiteralPath (Join-Path $root 'licenses/LICENSE') -Destination $root
        $required = @('transcribe.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-vulkan.dll', 'LICENSE')
        if ($Lane -eq 'cuda') {
            Resolve-Archive $cudart
            Resolve-Archive $cublas
            Expand-CudaRuntime $cudart $root @('cudart64_12.dll') 'cudart-LICENSE.txt'
            Expand-CudaRuntime $cublas $root @('cublas64_12.dll','cublasLt64_12.dll') 'cublas-LICENSE.txt'
            $required += 'ggml-cuda.dll', 'ggml-cpu.dll'
        }
        else { $required += 'ggml-cpu-x64.dll' }

        foreach ($name in $required) {
            if ((Get-Item -LiteralPath (Join-Path $root $name)).Length -eq 0) { throw "Empty $name in $root" }
        }
        $destination = Join-Path $NativeRoot "$rid/$Folder"
        New-Item -ItemType Directory -Path $destination -Force | Out-Null
        # The build publishes every library and program in here, so one left by an earlier release ships.
        $stale = @(Get-ChildItem -LiteralPath $destination -File -Force |
            Where-Object { $_.Extension -in '.dll', '.exe' -and -not (Test-Path -LiteralPath (Join-Path $root $_.Name)) })
        if ($stale -and -not $Force) {
            throw "$destination holds files that transcribe.cpp $release does not carry: $($stale.Name -join ', '). Use -Force to remove them."
        }
        foreach ($file in Get-ChildItem -LiteralPath $root -File) {
            if ($file.Name -eq 'contract.json') { continue }
            $out = Join-Path $destination $file.Name
            if ((Test-Path -LiteralPath $out) -and -not $Force) {
                if ((Get-Sha256 $out) -ne (Get-Sha256 $file.FullName)) {
                    throw "Existing file differs from the pinned archive: $out. Use -Force to replace it."
                }
                continue
            }
            Copy-Item -LiteralPath $file.FullName -Destination $out -Force
        }
        $stale | Remove-Item -Force
        Write-Host "Staged transcribe.cpp $release ($Lane) in $destination"
    }
    finally { $stage.Delete($true) }
}

if ($Backends -contains 'cpu' -or $Backends -contains 'vulkan') {
    Install-Modules $standard 'cpu-vulkan' 'asr'
}
if ($Backends -contains 'cuda') {
    Install-Modules $cuda 'cuda' 'asr-cuda'
    if ($IsWindows) {
        & (Join-Path $PSScriptRoot 'vendor-cuda.ps1') -InspectOnly -Destination (Join-Path $NativeRoot "$rid/asr-cuda")
    }
}
Write-Host 'Rebuild to copy the staged modules and licences into the output.'
