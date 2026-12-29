# Focused regression checks for measure-der.ps1 streaming PCM hashing and batched scoring.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -cne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

function Assert-Throws {
    param([scriptblock] $Action, [string] $ExpectedSubstring, [string] $Message)
    $threw = $false
    try { & $Action | Out-Null }
    catch {
        $threw = $true
        if ($_.Exception.Message -notlike "*$ExpectedSubstring*") {
            throw "$Message Expected error containing '$ExpectedSubstring', got '$($_.Exception.Message)'."
        }
    }
    if (-not $threw) { throw "$Message Expected an exception containing '$ExpectedSubstring'." }
}

function Get-BytesSha256 {
    param([byte[]] $Bytes)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($Bytes)) -replace '-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Write-TestWav {
    param(
        [string] $Path,
        [byte[]] $Pcm,
        [hashtable[]] $ExtraChunks = @(),
        [Nullable[uint32]] $DeclaredDataSize = $null
    )

    $stream = [IO.File]::Create($Path)
    try {
        $writer = [IO.BinaryWriter]::new($stream)
        $writer.Write([Text.Encoding]::ASCII.GetBytes('RIFF'))
        $writer.Write([uint32] 0) # placeholder filled after chunks
        $writer.Write([Text.Encoding]::ASCII.GetBytes('WAVE'))

        # Minimal 16-byte PCM fmt chunk.
        $writer.Write([Text.Encoding]::ASCII.GetBytes('fmt '))
        $writer.Write([uint32] 16)
        $writer.Write([uint16] 1)     # PCM
        $writer.Write([uint16] 1)     # mono
        $writer.Write([uint32] 16000) # sample rate
        $writer.Write([uint32] 32000) # byte rate
        $writer.Write([uint16] 2)     # block align
        $writer.Write([uint16] 16)    # bits per sample

        foreach ($chunk in $ExtraChunks) {
            $writer.Write([Text.Encoding]::ASCII.GetBytes([string] $chunk.Id))
            [byte[]] $payload = $chunk.Bytes
            $writer.Write([uint32] $payload.Length)
            $writer.Write($payload)
            if (($payload.Length % 2) -eq 1) { $writer.Write([byte] 0) }
        }

        $writer.Write([Text.Encoding]::ASCII.GetBytes('data'))
        $sizeToWrite = if ($null -ne $DeclaredDataSize) { [uint32] $DeclaredDataSize } else { [uint32] $Pcm.Length }
        $writer.Write($sizeToWrite)
        $writer.Write($Pcm)
        $writer.Flush()

        $riffSize = [uint32] ($stream.Length - 8)
        $null = $stream.Seek(4, [IO.SeekOrigin]::Begin)
        $writer.Write($riffSize)
        $writer.Flush()
    }
    finally { $stream.Dispose() }
}

$repo = Split-Path -Parent $PSScriptRoot
$scriptPath = Join-Path $PSScriptRoot 'measure-der.ps1'

# Load Get-PcmSha256 straight from measure-der.ps1 so the real implementation is exercised.
$tokens = $null
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref] $tokens, [ref] $parseErrors)
Assert-Equal 0 $parseErrors.Count 'measure-der.ps1 must parse cleanly.'
$fnAst = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-PcmSha256' }, $true)
if ($null -eq $fnAst) { throw 'Get-PcmSha256 was not found in measure-der.ps1.' }
. ([scriptblock]::Create($fnAst.Extent.Text))

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("uindosill-der-test-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null

try {
    # 1. Multi-buffer (>64 KiB) PCM stream hashes identically to full-buffer SHA-256.
    $largePcm = [byte[]]::new(200003)
    for ($i = 0; $i -lt $largePcm.Length; $i++) { $largePcm[$i] = [byte] (($i * 31 + 7) -band 0xFF) }
    $largeWav = Join-Path $tempRoot 'large.wav'
    Write-TestWav -Path $largeWav -Pcm $largePcm
    Assert-Equal (Get-BytesSha256 $largePcm) (Get-PcmSha256 $largeWav) 'Streaming hash must match full-buffer SHA-256 across >64 KiB buffers.'

    # 2. Odd-sized metadata chunk before data (tests word-alignment padding byte).
    $oddPcm = [byte[]] (10, 20, 30, 40, 50, 60)
    $oddWav = Join-Path $tempRoot 'odd-chunk.wav'
    Write-TestWav -Path $oddWav -Pcm $oddPcm -ExtraChunks @(@{ Id = 'JUNK'; Bytes = ([byte[]] (1, 2, 3, 4, 5)) })
    Assert-Equal (Get-BytesSha256 $oddPcm) (Get-PcmSha256 $oddWav) 'Odd-length chunks before data must respect word-alignment padding.'

    # 3. Truncated data chunk (header claims more bytes than remain in the file) hashes up to EOF.
    $truncPcm = [byte[]] (9, 8, 7, 6)
    $truncWav = Join-Path $tempRoot 'truncated.wav'
    Write-TestWav -Path $truncWav -Pcm $truncPcm -DeclaredDataSize 1024
    Assert-Equal (Get-BytesSha256 $truncPcm) (Get-PcmSha256 $truncWav) 'Truncated data chunk must hash available bytes up to EOF.'

    # 4. Empty data chunk hashes the empty byte sequence.
    $emptyPcm = [byte[]]::new(0)
    $emptyWav = Join-Path $tempRoot 'empty.wav'
    Write-TestWav -Path $emptyWav -Pcm $emptyPcm
    Assert-Equal (Get-BytesSha256 $emptyPcm) (Get-PcmSha256 $emptyWav) 'Empty data chunk must match empty SHA-256.'

    # 5. Error paths: non-WAVE file and missing data chunk.
    $notWav = Join-Path $tempRoot 'not.wav'
    [IO.File]::WriteAllBytes($notWav, [Text.Encoding]::ASCII.GetBytes('NOT_A_WAVE_FILE'))
    Assert-Throws { Get-PcmSha256 $notWav } 'not a RIFF/WAVE file' 'Non-WAVE input must fail.'

    $noData = Join-Path $tempRoot 'nodata.wav'
    [IO.File]::WriteAllBytes($noData, [Text.Encoding]::ASCII.GetBytes('RIFF' + "`0`0`0`0" + 'WAVE'))
    Assert-Throws { Get-PcmSha256 $noData } 'has no data chunk' 'WAVE without data chunk must fail.'

    # 6. Batched Score mode against the real CLI (when already built) matches per-file scoring exactly.
    $ranCliChecks = $false
    $exe = Join-Path $repo 'src/Parakeet.Cli/bin/Release/net10.0/uindosill.exe'
    if (-not (Test-Path -LiteralPath $exe)) { $exe = Join-Path $repo 'src/Parakeet.Cli/bin/Release/net10.0/uindosill' }
    if (Test-Path -LiteralPath $exe) {
        $ranCliChecks = $true
        $scorerDir = Join-Path $repo 'tests/fixtures/diarisation/scorer'
        $refsDir = Join-Path $tempRoot 'refs'
        $hypsDir = Join-Path $tempRoot 'hyps'
        $outDir = Join-Path $tempRoot 'out'
        $outNoOverlap = Join-Path $tempRoot 'out-no-overlap'
        New-Item -ItemType Directory -Force -Path $refsDir, $hypsDir | Out-Null

        $stems = @('crosstalk', 'perfect-relabelled', 'two-speakers-typical')
        foreach ($stem in $stems) {
            Copy-Item -LiteralPath (Join-Path $scorerDir "$stem.ref.rttm") -Destination (Join-Path $refsDir "$stem.rttm")
            Copy-Item -LiteralPath (Join-Path $scorerDir "$stem.hyp.rttm") -Destination (Join-Path $hypsDir "$stem.rttm")
        }
        # One stretch with reference only (unscored) and one with neither (unlabelled).
        Copy-Item -LiteralPath (Join-Path $scorerDir 'self-overlap.ref.rttm') -Destination (Join-Path $refsDir 'labelled-only.rttm')

        $manifestPath = Join-Path $tempRoot 'manifest.json'
        $manifest = @{
            schema = 1
            stretches = @(
                @{ id = 'crosstalk'; episode = 'e.mp3'; nominalVoices = 2 },
                @{ id = 'no-ref-yet'; episode = 'e.mp3'; nominalVoices = 2 },
                @{ id = 'perfect-relabelled'; episode = 'e.mp3'; nominalVoices = 2 },
                @{ id = 'labelled-only'; episode = 'e.mp3'; nominalVoices = 2 },
                @{ id = 'two-speakers-typical'; episode = 'e.mp3'; nominalVoices = 2 }
            )
        }
        $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

        & $scriptPath -Hypotheses $hypsDir -ReferenceDirectory $refsDir -ManifestPath $manifestPath `
            -OutputDirectory $outDir -System 'test-batch' -SkipBuild | Out-Null
        $summary = Get-Content -LiteralPath (Join-Path $outDir 'summary.json') -Raw | ConvertFrom-Json

        Assert-Equal 3 @($summary.stretches).Count 'Three ready stretches must be scored.'
        Assert-Equal 'no-ref-yet' ([string] ($summary.unlabelled -join ',')) 'Unlabelled stretches must be preserved.'
        Assert-Equal 'labelled-only' ([string] ($summary.unscored -join ',')) 'Unscored stretches must be preserved.'

        for ($i = 0; $i -lt $stems.Count; $i++) {
            $stem = $stems[$i]
            $row = $summary.stretches[$i]
            Assert-Equal $stem $row.id 'Manifest order must be preserved in batched output.'
            $singleRaw = & $exe der --reference (Join-Path $refsDir "$stem.rttm") --collar 0.25 --json (Join-Path $hypsDir "$stem.rttm")
            Assert-Equal 0 $LASTEXITCODE "Single-file uindosill der failed for $stem."
            $single = (($singleRaw -join "`n") | ConvertFrom-Json).hypotheses[0]
            Assert-Equal ([string] $single.headline.rate) ([string] $row.headline.rate) "Headline DER must match single-file scoring for $stem."
            Assert-Equal ([string] $single.strict.rate) ([string] $row.strict.rate) "Strict DER must match single-file scoring for $stem."
            Assert-Equal ([string] $single.overlapRegions.rate) ([string] $row.overlapRegions.rate) "Overlap DER must match single-file scoring for $stem."
        }

        # Verify -SkipOverlap propagates through the batched CLI call.
        & $scriptPath -Hypotheses $hypsDir -ReferenceDirectory $refsDir -ManifestPath $manifestPath `
            -OutputDirectory $outNoOverlap -System 'test-batch-skip' -SkipOverlap -SkipBuild | Out-Null
        $skipSummary = Get-Content -LiteralPath (Join-Path $outNoOverlap 'summary.json') -Raw | ConvertFrom-Json
        Assert-Equal $true $skipSummary.convention.skipOverlap '-SkipOverlap must be recorded.'
        $singleSkipRaw = & $exe der --reference (Join-Path $refsDir 'crosstalk.rttm') --collar 0.25 --skip-overlap --json (Join-Path $hypsDir 'crosstalk.rttm')
        $singleSkip = (($singleSkipRaw -join "`n") | ConvertFrom-Json).hypotheses[0]
        Assert-Equal ([string] $singleSkip.headline.rate) ([string] $skipSummary.stretches[0].headline.rate) '-SkipOverlap headline DER must match single-file scoring.'

        # Empty match throws without invoking der.
        $emptyHyps = Join-Path $tempRoot 'empty-hyps'
        New-Item -ItemType Directory -Force -Path $emptyHyps | Out-Null
        Assert-Throws {
            & $scriptPath -Hypotheses $emptyHyps -ReferenceDirectory $refsDir -ManifestPath $manifestPath `
                -OutputDirectory (Join-Path $tempRoot 'out-empty') -System 'empty' -SkipBuild
        } 'Nothing was scored' 'Zero ready stretches must still throw.'
    }
    else {
        Write-Warning "SKIPPED: Release CLI not found at $exe; batched DER CLI integration checks did not run."
    }
}
finally {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}

if ($ranCliChecks) {
    'DER harness checks passed.'
}
else {
    'DER unit checks passed (CLI integration checks skipped: Release CLI not built).'
}
