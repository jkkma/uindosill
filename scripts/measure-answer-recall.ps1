# Sourced by measure-answers.ps1 after it checks the transcript pin.
function Read-GoldSpans {
    param($Spans, [string] $QuestionId)
    foreach ($span in $Spans) {
        if (@($span).Count -ne 2 -or [int]$span[0] -lt 1 -or
            [int]$span[0] -gt [int]$span[1] -or [int]$span[1] -gt $segments.Count) {
            throw "Invalid gold span [$($span -join ', ')] in question '$QuestionId'."
        }
        [pscustomobject]@{ From = [int]$span[0]; To = [int]$span[1] }
    }
}

function Get-RelevanceRank {
    param($Hit, [string] $Selection)
    if ($Selection -eq 'bm25') { return Get-Prop $Hit 'relevanceRank' ([int]$Hit.rank) }
    return Get-Prop $Hit 'relevanceRank'
}

function Score-AnswerRecallQuestion {
    param($Question, $Result, [string] $Selection)
    $hits = @($Result.hits)
    $groups = @(Get-Prop $Question.gold 'requiredFacts' @())
    $legacyRanges = @(Read-GoldSpans @(Get-Prop $Question.gold 'segments' @()) $Question.id)
    $ids = [System.Collections.Generic.HashSet[string]]::new()
    $factSpans = @(
        foreach ($group in $groups) {
            $spans = @(Read-GoldSpans $group.alternatives $Question.id)
            if ($spans.Count -eq 0 -or [string]::IsNullOrWhiteSpace($group.id) -or -not $ids.Add($group.id)) {
                throw "Question '$($Question.id)' requires unique fact ids and at least one alternative span per fact."
            }
            [pscustomobject]@{ id = [string]$group.id; spans = $spans }
        }
    )
    $ranges = if ($legacyRanges.Count) { $legacyRanges } else { $factSpans | ForEach-Object { $_.spans } }
    $covered = [System.Collections.Generic.HashSet[int]]::new()
    $firstHitPosition = $null
    $firstPromptOrder = $null
    $firstRelevanceRank = $null
    foreach ($hit in $hits) {
        foreach ($sid in ([int]$hit.firstSegment..[int]$hit.lastSegment)) { $null = $covered.Add($sid) }
        if (@($ranges | Where-Object { $hit.firstSegment -le $_.To -and $_.From -le $hit.lastSegment }).Count) {
            if ($null -eq $firstHitPosition) {
                $firstHitPosition = [int]$hit.rank
                $firstPromptOrder = Get-Prop $hit 'promptOrder' $firstHitPosition
            }
            $rank = Get-RelevanceRank $hit $Selection
            if ($null -ne $rank -and ($null -eq $firstRelevanceRank -or $rank -lt $firstRelevanceRank)) {
                $firstRelevanceRank = [int]$rank
            }
        }
    }
    $facts = @(
        foreach ($fact in $factSpans) {
            $full = $false
            foreach ($span in $fact.spans) {
                if (@(($span.From..$span.To) | Where-Object { -not $covered.Contains($_) }).Count -eq 0) {
                    $full = $true
                    break
                }
            }
            [pscustomobject]@{ id = $fact.id; covered = $full }
        }
        if ($groups.Count -eq 0) {
            [pscustomobject]@{ id = 'legacy-alternative-spans'; covered = ($null -ne $firstHitPosition) }
        }
    )
    $coveredCount = @($facts | Where-Object covered).Count
    return [pscustomobject]@{
        id = [string]$Question.id; kind = [string]$Question.kind
        hit = ($null -ne $firstHitPosition); firstHitRank = $firstHitPosition
        firstHitPromptOrder = $firstPromptOrder; firstHitRelevanceRank = $firstRelevanceRank
        retrieval = Get-Prop $Result 'retrieval' $Selection
        top = @($hits | ForEach-Object { [string]$_.citation })
        evidence = @($hits | ForEach-Object {
            [pscustomobject]@{
                citation = $_.citation; promptOrder = Get-Prop $_ 'promptOrder' $_.rank
                relevanceRank = Get-RelevanceRank $_ $Selection
            }
        })
        allRequired = ($coveredCount -eq $facts.Count)
        coveredRequiredFacts = $coveredCount; requiredFactCount = $facts.Count
        fractionCovered = $coveredCount / $facts.Count
        requiredFacts = $facts
    }
}

function Measure-AnswerRecall {
    param([int[]] $Depths, [int] $PrimaryDepth, [string] $Selection, [string] $Executable)
    $legacyKinds = @('pointed', 'paraphrase', 'who-said')
    $eligible = @($questions | Where-Object {
        (Get-Prop $_ 'recall' ($legacyKinds -contains [string]$_.kind)) -and
            (@(Get-Prop $_.gold 'requiredFacts' @()).Count -gt 0 -or
                @(Get-Prop $_.gold 'segments' @()).Count -gt 0)
    })
    if (-not $Executable) {
        $Executable = Join-Path $repo 'src/Parakeet.Cli/bin/Release/net10.0/uindosill.exe'
        if (-not (Test-Path -LiteralPath $Executable)) {
            $Executable = Join-Path $repo 'src/Parakeet.Cli/bin/Release/net10.0/uindosill'
        }
    }
    $uniqueDepths = @($Depths | Select-Object -Unique)
    if ($eligible.Count -eq 0 -or $uniqueDepths.Count -eq 0 -or -not (Test-Path -LiteralPath $Executable -PathType Leaf)) { return }

    # Pass all requested depths in one `uindosill retrieve` invocation so transcript parsing,
    # windowing, BM25 indexing, and optional local embedding preparation run once instead of N times.
    $retrieveArgs = @('retrieve', $TranscriptPath, '--json', '-k', ($uniqueDepths -join ','))
    if ($Selection -eq 'bm25') { $retrieveArgs += '--bm25' }
    foreach ($q in $eligible) { $retrieveArgs += @('-q', [string]$q.question) }
    $retrieved = (& $Executable @retrieveArgs) -join [Environment]::NewLine
    if ($LASTEXITCODE -ne 0) { throw "uindosill retrieve exited $LASTEXITCODE; recall cannot be scored." }
    $retrievedDoc = $retrieved | ConvertFrom-Json

    if ($uniqueDepths.Count -eq 1) {
        if ($retrievedDoc.selection -ne $Selection -or [int]$retrievedDoc.top -ne $uniqueDepths[0] -or
            @($retrievedDoc.results).Count -ne $eligible.Count) {
            throw 'uindosill retrieve did not report the requested selector, depth and question count.'
        }
        $depthBlocks = @([pscustomobject]@{ top = [int]$retrievedDoc.top; results = @($retrievedDoc.results) })
    }
    else {
        $rawDepths = @(Get-Prop $retrievedDoc 'depths' @())
        if ($retrievedDoc.selection -ne $Selection -or $rawDepths.Count -ne $uniqueDepths.Count) {
            throw 'uindosill retrieve did not report the requested selector and depths.'
        }
        $depthBlocks = $rawDepths
    }

    $byDepth = [ordered]@{}
    for ($d = 0; $d -lt $uniqueDepths.Count; $d++) {
        $depth = $uniqueDepths[$d]
        $block = $depthBlocks[$d]
        $blockResults = @($block.results)
        if ([int]$block.top -ne $depth -or $blockResults.Count -ne $eligible.Count) {
            throw 'uindosill retrieve did not report the requested selector, depth and question count.'
        }
        $scored = @(
            for ($i = 0; $i -lt $eligible.Count; $i++) {
                $q = $eligible[$i]
                $result = $blockResults[$i]
                if ($result.question -cne $q.question.Trim()) { throw "Unexpected retrieve question at index $i." }
                Score-AnswerRecallQuestion $q $result $Selection
            }
        )
        $byKind = [ordered]@{}
        foreach ($kind in ($scored | Group-Object kind)) {
            $byKind[$kind.Name] = [ordered]@{
                hits = @($kind.Group | Where-Object hit).Count; of = $kind.Count
                allRequiredHits = @($kind.Group | Where-Object allRequired).Count
                meanFractionCovered = ($kind.Group | Measure-Object -Property fractionCovered -Average).Average
            }
        }
        $byDepth[[string]$depth] = [ordered]@{
            selection = $Selection; scope = 'standalone-retrieval-mode'; k = $depth
            windows = [int]$retrievedDoc.windows; byKind = $byKind
            overallHits = @($scored | Where-Object hit).Count; overallOf = $scored.Count
            allRequiredHits = @($scored | Where-Object allRequired).Count
            meanFractionCovered = ($scored | Measure-Object -Property fractionCovered -Average).Average
            questions = $scored
        }
    }
    $primary = [ordered]@{}
    foreach ($entry in $byDepth[[string]$PrimaryDepth].GetEnumerator()) { $primary[$entry.Key] = $entry.Value }
    $primary.byDepth = $byDepth
    return $primary
}
