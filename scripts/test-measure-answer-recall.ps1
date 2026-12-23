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
'Recall scoring checks passed.'
