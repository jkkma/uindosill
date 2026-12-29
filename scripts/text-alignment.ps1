# These Core sources compile standalone for the CLI and the transcript comparison scripts.
# A PowerShell session that has already loaded the types keeps its original version.
$textSources = @('WordAlignment.cs', 'TranscriptNormalizer.cs') |
    ForEach-Object { Join-Path $PSScriptRoot '..' 'src' 'Parakeet.Core' 'Text' $_ }
foreach ($source in $textSources) {
    if (-not (Test-Path -LiteralPath $source)) { throw "Alignment source not found: $source" }
}
try {
    Add-Type -Path $textSources -ErrorAction Stop | Out-Null
}
catch {
    if (-not ('Parakeet.Core.Text.WordAlignment' -as [type])) { throw }
}
