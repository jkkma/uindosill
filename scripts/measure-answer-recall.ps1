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

function Read-QuestionGold {
    param($Question)
    $gold = $Question.gold
    $groups = @(Get-Prop $gold 'requiredFacts' @())
    $legacyRanges = @(Read-GoldSpans @(Get-Prop $gold 'segments' @()) $Question.id)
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
    $ranges = if ($legacyRanges.Count) { $legacyRanges } else { @($factSpans | ForEach-Object { $_.spans }) }
    return [pscustomobject]@{
        Groups       = $groups
        LegacyRanges = $legacyRanges
        FactSpans    = $factSpans
        Ranges       = $ranges
    }
}

function Score-AnswerRecallQuestion {
    param($Question, $Result, [string] $Selection)
    $hits = @($Result.hits)
    $parsedGold = Read-QuestionGold $Question
    $groups = @($parsedGold.Groups)
    $factSpans = @($parsedGold.FactSpans)
    $ranges = @($parsedGold.Ranges)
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

function Invoke-RetrieveCli {
    param([string] $Executable, [string[]] $Arguments)
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $Executable
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    foreach ($arg in $Arguments) { $null = $psi.ArgumentList.Add($arg) }

    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $psi
    try {
        if (-not $process.Start()) { throw "Could not start $Executable." }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            Stdout   = $stdoutTask.GetAwaiter().GetResult()
            Stderr   = $stderrTask.GetAwaiter().GetResult()
        }
    }
    finally {
        $process.Dispose()
    }
}

function Test-LegacyMultiTopRejection {
    param([int] $ExitCode, [string] $Stdout, [string] $Stderr, [int[]] $Depths, [string] $DepthArg)
    # Match only the exact exit-2 usage error emitted by pre-multi-depth `uindosill retrieve`
    # when every requested depth is already a valid integer in 1..1000. Any other usage,
    # runtime, or model failure must propagate without retrying.
    if ($ExitCode -ne 2 -or $Depths.Count -le 1) { return $false }
    if (@($Depths | Where-Object { $_ -lt 1 -or $_ -gt 1000 }).Count -gt 0) { return $false }
    if (-not [string]::IsNullOrWhiteSpace($Stdout) -or [string]::IsNullOrWhiteSpace($Stderr)) { return $false }
    $expected = "--top needs an integer between 1 and 1000, got '$DepthArg'."
    return $Stderr.Trim() -ceq $expected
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

    function New-RetrieveArgs([string] $TopArg) {
        $argsList = @('retrieve', $TranscriptPath, '--json', '-k', $TopArg)
        if ($Selection -eq 'bm25') { $argsList += '--bm25' }
        foreach ($q in $eligible) { $argsList += @('-q', [string]$q.question) }
        return , $argsList
    }

    # Pass all requested depths in one `uindosill retrieve` invocation so transcript parsing,
    # windowing, BM25 indexing, and optional local embedding preparation run once instead of N times.
    $depthArg = $uniqueDepths -join ','
    $run = Invoke-RetrieveCli -Executable $Executable -Arguments (New-RetrieveArgs $depthArg)
    $depthBlocks = @()
    $windowCount = $null

    if ($run.ExitCode -eq 0) {
        if (-not [string]::IsNullOrEmpty($run.Stderr)) { [Console]::Error.Write($run.Stderr) }
        $retrievedDoc = $run.Stdout | ConvertFrom-Json
        $windowCount = [int]$retrievedDoc.windows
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
    }
    elseif (Test-LegacyMultiTopRejection -ExitCode $run.ExitCode -Stdout $run.Stdout -Stderr $run.Stderr -Depths $uniqueDepths -DepthArg $depthArg) {
        # Archived/baseline CLI builds (passed via -CliPath) only accept one -k integer per call.
        # Fall back to one invocation per depth only for that exact usage error.
        $collected = [System.Collections.Generic.List[object]]::new()
        foreach ($depth in $uniqueDepths) {
            $singleRun = Invoke-RetrieveCli -Executable $Executable -Arguments (New-RetrieveArgs ([string]$depth))
            if (-not [string]::IsNullOrEmpty($singleRun.Stderr)) { [Console]::Error.Write($singleRun.Stderr) }
            if ($singleRun.ExitCode -ne 0) { throw "uindosill retrieve exited $($singleRun.ExitCode); recall cannot be scored." }
            $singleDoc = $singleRun.Stdout | ConvertFrom-Json
            if ($singleDoc.selection -ne $Selection -or [int]$singleDoc.top -ne $depth -or
                @($singleDoc.results).Count -ne $eligible.Count) {
                throw 'uindosill retrieve did not report the requested selector, depth and question count.'
            }
            if ($null -eq $windowCount) { $windowCount = [int]$singleDoc.windows }
            $collected.Add([pscustomobject]@{ top = [int]$singleDoc.top; results = @($singleDoc.results) })
        }
        $depthBlocks = $collected.ToArray()
    }
    else {
        if (-not [string]::IsNullOrEmpty($run.Stderr)) { [Console]::Error.Write($run.Stderr) }
        throw "uindosill retrieve exited $($run.ExitCode); recall cannot be scored."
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
            windows = $windowCount; byKind = $byKind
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
