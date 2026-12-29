# Focused regression checks for the RecallOnly scoring contract. No weights or CLI required.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-Prop {
    param($Object, [string] $Name, $Default = $null)
    $property = $Object.PSObject.Properties[$Name]
    if ($null -ne $property -and $null -ne $property.Value) { return $property.Value }
    return $Default
}

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -cne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

. (Join-Path $PSScriptRoot 'measure-answer-recall.ps1')
$segments = 1..12
$question = @'
{
    "id": "atlas", "kind": "pointed", "gold": {
        "requiredFacts": [
            {"id": "decision", "alternatives": [[1, 2], [12, 12]]},
            {"id": "budget", "alternatives": [[7, 7]]}
        ]
    }
}
'@ | ConvertFrom-Json

$result = '{"hits":[{"firstSegment":1,"lastSegment":1,"rank":1,"relevanceRank":3,"promptOrder":1,"citation":"[S1]"},{"firstSegment":7,"lastSegment":7,"rank":2,"relevanceRank":1,"promptOrder":2,"citation":"[S7]"}]}' |
    ConvertFrom-Json
$row = Score-AnswerRecallQuestion $question $result 'ask'
Assert-Equal $true $row.hit 'Legacy overlap finds the budget.'
Assert-Equal $false $row.allRequired 'One segment of a two-segment alternative is insufficient.'
Assert-Equal 0.5 $row.fractionCovered 'Exactly one of two facts was present.'
Assert-Equal 1 $row.firstHitRank 'Legacy first rank retains prompt order.'
Assert-Equal 1 $row.firstHitRelevanceRank 'Earliest relevant hit by relevance is the budget.'
Assert-Equal 3 $row.evidence[0].relevanceRank 'The first prompt position need not be the most relevant.'
Assert-Equal 1 $row.evidence[0].promptOrder 'Chronological prompt position is explicit.'

$result.hits += '{"firstSegment":12,"lastSegment":12,"rank":3,"relevanceRank":2,"promptOrder":3,"citation":"[S12]"}' | ConvertFrom-Json
$row = Score-AnswerRecallQuestion $question $result 'ask'
Assert-Equal $true $row.allRequired 'The alternate decision span and budget are sufficient.'

$result = '{"hits":[{"firstSegment":1,"lastSegment":1,"rank":1,"citation":"[S1]"},{"firstSegment":2,"lastSegment":2,"rank":2,"citation":"[S2]"},{"firstSegment":7,"lastSegment":7,"rank":3,"citation":"[S7]"}]}' |
    ConvertFrom-Json
$row = Score-AnswerRecallQuestion $question $result 'ask'
Assert-Equal $true $row.allRequired 'Multiple returned windows may jointly cover an alternative.'
Assert-Equal $null $row.firstHitRelevanceRank 'Old Ask builds cannot supply true relevance order.'

$question = '{"id":"atlas","kind":"pointed","gold":{"segments":[[8,9],[1,2]]}}' | ConvertFrom-Json
$row = Score-AnswerRecallQuestion $question $result 'bm25'
Assert-Equal $true $row.allRequired 'Legacy labels preserve any-overlap behavior.'
Assert-Equal 1 $row.firstHitRelevanceRank 'Old BM25 builds emit true relevance rank in rank.'

$row = Score-AnswerRecallQuestion $question ([pscustomobject]@{hits = @()}) 'ask'
Assert-Equal $false $row.hit 'Empty evidence has no hit.'
Assert-Equal 0 $row.fractionCovered 'Empty evidence covers no facts.'

# End-to-end equivalence check against the built Release CLI (when present):
# one batched multi-depth invocation (-k 4,6,8) must match three separate invocations exactly.
$repo = Split-Path -Parent $PSScriptRoot
$cli = Join-Path $repo 'src/Parakeet.Cli/bin/Release/net10.0/uindosill.exe'
if (-not (Test-Path -LiteralPath $cli)) { $cli = Join-Path $repo 'src/Parakeet.Cli/bin/Release/net10.0/uindosill' }
if (Test-Path -LiteralPath $cli -PathType Leaf) {
    $tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("uindosill-recall-test-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null
    try {
        $segList = @(
            @{ start = 0.0;   end = 10.0;  text = 'Opening budget review for quarter one.' },
            @{ start = 60.0;  end = 70.0;  text = 'It added the travel budget cap.' },
            @{ start = 120.0; end = 130.0; text = 'It also reviewed contractor rates.' },
            @{ start = 180.0; end = 190.0; text = 'Unrelated facilities update.' },
            @{ start = 240.0; end = 250.0; text = 'Quarterly budget allocation for engineering.' },
            @{ start = 300.0; end = 310.0; text = 'It confirmed headcount budget targets.' },
            @{ start = 360.0; end = 370.0; text = 'Unrelated hiring timeline.' },
            @{ start = 420.0; end = 430.0; text = 'Warehouse demonstration moved to Thursday.' },
            @{ start = 480.0; end = 490.0; text = 'Final budget signoff and audit calendar.' },
            @{ start = 540.0; end = 550.0; text = 'It closed the budget thread.' },
            @{ start = 600.0; end = 610.0; text = 'Backup sensor assembly notes.' },
            @{ start = 660.0; end = 670.0; text = 'Closing remarks for the meeting.' }
        )
        $TranscriptPath = Join-Path $tempRoot 'transcript.json'
        @{ segments = $segList; language = 'en' } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $TranscriptPath -Encoding UTF8
        $segments = $segList
        $questions = @(
            ([pscustomobject]@{
                id = 'q-budget'; kind = 'pointed'; recall = $true
                question = 'What was decided about the budget?'
                gold = [pscustomobject]@{ requiredFacts = @(
                    [pscustomobject]@{ id = 'cap'; alternatives = @(,@(2, 2)) },
                    [pscustomobject]@{ id = 'signoff'; alternatives = @(,@(9, 9)) }
                ) }
            }),
            ([pscustomobject]@{
                id = 'q-demo'; kind = 'pointed'; recall = $true
                question = 'When is the warehouse demonstration?'
                gold = [pscustomobject]@{ segments = @(,@(8, 8)) }
            })
        )

        foreach ($sel in @('ask', 'bm25')) {
            $batched = Measure-AnswerRecall -Depths @(4, 6, 8) -PrimaryDepth 8 -Selection $sel -Executable $cli
            Assert-Equal 8 $batched.k "Primary depth must be 8 for $sel."
            Assert-Equal '4,6,8' (($batched.byDepth.Keys) -join ',') "byDepth keys must match requested order for $sel."

            foreach ($k in @(4, 6, 8)) {
                $single = Measure-AnswerRecall -Depths @($k) -PrimaryDepth $k -Selection $sel -Executable $cli
                $expectedJson = $single.byDepth[[string]$k] | ConvertTo-Json -Depth 12 -Compress
                $actualJson = $batched.byDepth[[string]$k] | ConvertTo-Json -Depth 12 -Compress
                Assert-Equal $expectedJson $actualJson "Batched recall@$k must match standalone recall@$k for $sel."
            }

            $custom = Measure-AnswerRecall -Depths @(2, 5) -PrimaryDepth 5 -Selection $sel -Executable $cli
            Assert-Equal 5 $custom.k "Custom primary depth must be 5 for $sel."
            Assert-Equal '2,5' (($custom.byDepth.Keys) -join ',') "Custom byDepth keys must match for $sel."
        }
    }
    finally {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

'Recall scoring checks passed.'
