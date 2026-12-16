namespace Parakeet.Core.Retrieval;

/// <summary>
/// Retrieves a topic's surrounding discussion, keeping the original cover windows as citations.
/// A speaker often names the subject once and then explains it using pronouns; ranking isolated
/// minutes alone drops that explanation in favour of unrelated mentions elsewhere.
/// </summary>
public static class TopicWindowSelector
{
    private const int PassageSeconds = 300;
    private const int BoundarySeconds = 60;

    // Question scaffolding, not a general stopword list: words such as "remake", "cost" and
    // "opinion" remain searchable. Other languages are passed through unchanged. Falling back
    // when nothing remains preserves literal questions about these words themselves.
    private static readonly HashSet<string> QuestionWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "about", "of", "on", "in", "at", "to", "for", "and", "or",
        "what", "which", "who", "whom", "when", "where", "why", "how",
        "do", "does", "did", "is", "are", "was", "were", "be", "been",
        "have", "has", "had", "can", "could", "would", "should",
        "i", "me", "my", "you", "your", "we", "our", "they", "their", "them",
        "he", "his", "him", "she", "her", "it", "its", "this", "that", "these", "those",
        "say", "says", "said", "saying", "talk", "talks", "talked", "talking",
        "discuss", "discusses", "discussed", "discussing", "mention", "mentioned",
        "think", "thinks", "thought", "thinking", "feel", "felt", "tell", "tells", "told",
        "explain", "please", "video", "recording", "transcript", "hosts", "speakers",
        "also", "else", "more",
        "s", "t", "ve", "re", "ll", "d", "m",
    };

    private static readonly string[] DecisionTerms = ["decide", "decides", "decided", "deciding", "decision", "decisions"];

    private static readonly Dictionary<string, string> IssuePlurals = new(StringComparer.Ordinal)
    {
        ["problem"] = "problems", ["issue"] = "issues", ["risk"] = "risks",
        ["challenge"] = "challenges", ["concern"] = "concerns", ["obstacle"] = "obstacles",
    };

    private static readonly HashSet<string> DecisionQuestionWords = new(StringComparer.Ordinal)
    {
        "make", "makes", "made", "making", "reach", "reaches", "reached", "reaching",
        "finally", "ultimately", "eventually", "actually", "really", "regarding", "concerning",
    };

    /// <summary>
    /// Ranks five-minute passages by query-term coverage, then BM25. Only passages with the best
    /// coverage are expanded: a passage matching both a title and "remake" takes precedence over
    /// a different game's remake. One neighbouring minute on each side preserves boundary turns.
    /// The character allowance includes citation brackets and separators, as sent to the model.
    /// No window is truncated. If matching passages exist but none of their anchors fits, an
    /// explicit budget failure prevents the caller mistaking that for absent source evidence.
    /// </summary>
    /// <param name="cover">Non-overlapping windows, normally built with TranscriptWindowOptions.Cover.</param>
    /// <param name="question">The question as typed, in any language.</param>
    /// <param name="budgetChars">Hard upper bound on evidence characters, including citation overhead.</param>
    /// <param name="maxWindows">Hard upper bound on the number of fine citation windows returned.</param>
    /// <param name="referenceGroups">The complete support for each remembered claim, in priority order.</param>
    /// <param name="measureText">Optional weighted measure for budgeting transcript text by script.</param>
    /// <param name="additionalSpeakerWindows">Previously uncited speech by the referenced speaker, ordered by closeness to the previous answer.</param>
    /// <param name="speakerRelevance">Optional preference for topic hits by or referring to a previously identified speaker.</param>
    public static IReadOnlyList<TranscriptWindow> Select(
        IReadOnlyList<TranscriptWindow> cover, string question, int budgetChars, int maxWindows = 12,
        IReadOnlyList<IReadOnlyList<TranscriptWindow>>? referenceGroups = null, Func<string, int>? measureText = null,
        IReadOnlyList<TranscriptWindow>? additionalSpeakerWindows = null, Func<TranscriptWindow, int>? speakerRelevance = null)
    {
        ArgumentNullException.ThrowIfNull(cover);
        ArgumentNullException.ThrowIfNull(question);
        ArgumentOutOfRangeException.ThrowIfNegative(budgetChars);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWindows, 1);

        if (cover.Count == 0)
        {
            return [];
        }

        var windows = cover
            .DistinctBy(window => (window.FirstSegment, window.LastSegment))
            .OrderBy(window => window.Start)
            .ThenBy(window => window.FirstSegment)
            .ToArray();
        int[][] groups = [];
        int[] newSpeech = [];
        if (referenceGroups is { Count: > 0 } || additionalSpeakerWindows is { Count: > 0 })
        {
            var lookup = windows.Select((window, index) => (window, index))
                .ToDictionary(item => item.window, item => item.index);
            groups = (referenceGroups ?? []).Where(group => group.Count > 0 && group.All(lookup.ContainsKey))
                .Select(group => group.Select(window => lookup[window]).Distinct().ToArray()).ToArray();
            newSpeech = (additionalSpeakerWindows ?? []).Where(lookup.ContainsKey)
                .Select(window => lookup[window]).Distinct().ToArray();
        }

        // Missing or empty references are equivalent to an ordinary lexical question. Only
        // candidates from this cover can suppress the literal fallback or exhaust its budget.
        var hasReferences = groups.Length > 0 || newSpeech.Length > 0;
        var queryTerms = SearchTokenizer.QueryTerms(question);
        var allTerms = queryTerms.Distinct(StringComparer.Ordinal).ToArray();
        var hasIssueTerm = allTerms.Any(term => IssuePlurals.ContainsKey(term) || IssuePlurals.ContainsValue(term));
        var asksWhatCameUp = hasIssueTerm && queryTerms.Take(queryTerms.Count - 1).Select((term, index) => (term, index))
            .Any(item => item.term is "came" or "come" && queryTerms[item.index + 1] == "up");
        var terms = allTerms.Where(term => !QuestionWords.Contains(term)
            && !(asksWhatCameUp && term is "came" or "come" or "up"))
            .Select(term => IssuePlurals.ContainsValue(term) ? term[..^1] : term).Distinct(StringComparer.Ordinal).ToArray();
        if (terms.Length == 0 && !hasReferences)
        {
            terms = allTerms;
        }

        if (terms.Length == 0 && !hasReferences)
        {
            return [];
        }

        var decisionQuery = terms.Intersect(DecisionTerms, StringComparer.Ordinal).Any();
        var coverageTerms = terms;
        var expandedTerms = terms;
        if (decisionQuery)
        {
            var lexicalTerms = terms.Except(DecisionTerms, StringComparer.Ordinal).ToArray();
            var action = DecisionAction(queryTerms);
            coverageTerms = lexicalTerms.Where(term => term == action || !DecisionQuestionWords.Contains(term)).ToArray();
            expandedTerms = coverageTerms.Length == 0 ? DecisionTerms : lexicalTerms.Concat(DecisionTerms).ToArray();
        }

        expandedTerms = expandedTerms.Concat(expandedTerms.Where(IssuePlurals.ContainsKey).Select(term => IssuePlurals[term]))
            .ToArray();
        var fineHits = new Bm25Retriever(windows).RetrieveTerms(expandedTerms, windows.Length);
        var fineScores = fineHits.ToDictionary(hit => hit.Window.CitationId, hit => hit.Score);
        var termSets = windows.Select(window => SearchTokenizer.IndexTerms(window.Text)
            .ToHashSet(StringComparer.Ordinal)).ToArray();

        var windowCoverage = termSets.Select(set => Coverage(set.Contains)).ToArray();
        var speakerPriority = windows.Select(window => speakerRelevance?.Invoke(window) ?? 0).ToArray();
        var costs = windows.Select(window =>
            (long)(measureText?.Invoke(window.Text) ?? window.Text.Length) + window.CitationId.Length + 4).ToArray();
        var referenced = new HashSet<int>();
        var selected = new HashSet<int>();
        long remaining = budgetChars;

        if (hasReferences)
        {
            referenced.UnionWith(groups.SelectMany(group => group));
            var lexical = RankWindows(Enumerable.Range(0, windows.Length)).Where(index => windowCoverage[index].Total > 0);
            var fresh = newSpeech.Concat(lexical).Where(index => !referenced.Contains(index)).Distinct().ToArray();

            // First find a complete antecedent that can coexist with one fresh match. Reserve
            // both before expanding either passage or consuming space on other prior claims.
            foreach (var group in groups)
            {
                if (fresh.Any(index => TryAddGroup(group.Append(index))))
                {
                    break;
                }
            }

            if (selected.Count == 0 && !groups.Any(TryAddGroup) && !fresh.Any(TryAdd))
            {
                // A claim can need more windows than this request allows. Use the ranked
                // transcript passages that fit, with no expansion into unrelated neighbours.
                // Only claims with all their original sources are passed on as prior prose.
                foreach (var index in RankWindows(referenced))
                {
                    TryAdd(index);
                    if (selected.Count == maxWindows)
                    {
                        break;
                    }
                }

                if (selected.Count > 0)
                {
                    return SelectedWindows();
                }
            }

            foreach (var group in groups)
            {
                TryAddGroup(group);
            }

            foreach (var index in newSpeech)
            {
                TryAdd(index);
            }
        }

        // Reserve a matching window attributable to the requested speaker before another
        // passage spends the budget on a different voice. An indirect report can also match.
        if (speakerRelevance is not null)
        {
            RankWindows(Enumerable.Range(0, windows.Length))
                .Where(index => speakerPriority[index] > 0 && windowCoverage[index].Total > 0)
                .Any(TryAdd);
        }

        var passages = windows.Select((window, index) => (window, index))
            .GroupBy(item => (long)Math.Floor(item.window.Start.TotalSeconds / PassageSeconds))
            .Select(group => new Passage(group.Select(item => item.index).ToArray(), windows))
            .ToArray();
        var passageHits = new Bm25Retriever(passages.Select(passage => passage.Window).ToArray())
            .RetrieveTerms(expandedTerms, passages.Length);
        var passageScores = passageHits.ToDictionary(hit => hit.Window.CitationId, hit => hit.Score);
        var ranked = passages.Select(passage => new
            {
                Passage = passage,
                Coverage = Coverage(term => passage.Indices.Any(index => termSets[index].Contains(term))),
                HasReference = passage.Indices.Any(referenced.Contains),
                Score = passageScores.GetValueOrDefault(passage.Window.CitationId),
            })
            .Where(item => item.Coverage.Total > 0)
            .OrderByDescending(item => item.Coverage)
            .ThenByDescending(item => item.HasReference)
            .ThenByDescending(item => item.Score)
            .ThenBy(item => item.Passage.Window.Start)
            .ToArray();

        if (ranked.Length == 0 && selected.Count == 0 && !hasReferences)
        {
            return [];
        }

        var bestPassages = ranked.TakeWhile(item => item.Coverage == ranked[0].Coverage).ToArray();
        foreach (var item in bestPassages)
        {
            if (selected.Count == maxWindows)
            {
                break;
            }

            // Start at actual matching evidence, so a tight allowance never spends itself on
            // context while dropping the line that made this passage relevant.
            var anchor = RankWindows(item.Passage.Indices).First(index => windowCoverage[index].Total > 0);
            var first = item.Passage.Indices[0];
            var last = item.Passage.Indices[^1];
            if (first > 0 && windows[first].Start - windows[first - 1].End <= TimeSpan.FromSeconds(BoundarySeconds))
            {
                first--;
            }

            if (last + 1 < windows.Length
                && windows[last + 1].Start - windows[last].End <= TimeSpan.FromSeconds(BoundarySeconds))
            {
                last++;
            }

            if (!TryAdd(anchor))
            {
                continue;
            }

            // Grow both sides without jumping a window that did not fit. A tight budget can
            // shorten a passage, but cannot turn it into disconnected snippets presented as
            // contiguous context. The closest temporal neighbour goes first, earlier on ties.
            var left = anchor - 1;
            var right = anchor + 1;
            while ((left >= first || right <= last) && selected.Count < maxWindows)
            {
                var goLeft = left >= first && (right > last
                    || windows[anchor].Start - windows[left].End <= windows[right].Start - windows[anchor].End);
                if (goLeft)
                {
                    if (windows[left + 1].Start - windows[left].End > TimeSpan.FromSeconds(BoundarySeconds)
                        || !TryAdd(left))
                    {
                        left = first - 1;
                    }
                    else
                    {
                        left--;
                    }
                }
                else if (windows[right].Start - windows[right - 1].End > TimeSpan.FromSeconds(BoundarySeconds)
                    || !TryAdd(right))
                {
                    right = last + 1;
                }
                else
                {
                    right++;
                }
            }

            if (selected.Count == maxWindows)
            {
                break;
            }
        }

        // A second direct hit can be in the same five-minute bucket and still be separated
        // by silence or a window that did not fit. Add the hit, without spanning the gap.
        foreach (var index in RankWindows(bestPassages.SelectMany(item => item.Passage.Indices))
            .Where(index => windowCoverage[index].Total > 0 && !selected.Contains(index)))
        {
            if (selected.Count == maxWindows)
            {
                break;
            }

            TryAdd(index);
        }

        if (selected.Count == 0)
        {
            throw new InvalidOperationException(
                "Matching transcript evidence exceeds the answer's character budget. "
                + "Split the oversized transcript window or read the whole transcript.");
        }

        return SelectedWindows();

        TranscriptWindow[] SelectedWindows() => selected.Order().Select(index => windows[index]).ToArray();

        (int Total, int Topic) Coverage(Func<string, bool> contains)
        {
            // Count decision inflections as one concept, then favour substantive matches
            // on ties. The topic can appear anywhere, as in "what pricing decision".
            var lexical = coverageTerms.Count(term => contains(term)
                || (IssuePlurals.TryGetValue(term, out var plural) && contains(plural)));
            return (lexical + (decisionQuery && DecisionTerms.Any(contains) ? 1 : 0), decisionQuery ? lexical : 0);
        }

        IOrderedEnumerable<int> RankWindows(IEnumerable<int> candidates) => candidates
            .OrderByDescending(index => speakerPriority[index])
            .ThenByDescending(index => windowCoverage[index])
            .ThenByDescending(referenced.Contains)
            .ThenByDescending(index => fineScores.GetValueOrDefault(windows[index].CitationId))
            .ThenBy(index => index);

        bool TryAddGroup(IEnumerable<int> group)
        {
            var additions = group.Where(index => !selected.Contains(index)).ToArray();
            var cost = additions.Sum(index => costs[index]);
            if (additions.Length > maxWindows - selected.Count || cost > remaining)
            {
                return false;
            }

            selected.UnionWith(additions);
            remaining -= cost;
            return true;
        }

        bool TryAdd(int index)
        {
            if (selected.Contains(index))
            {
                return true;
            }

            var cost = costs[index];
            if (selected.Count >= maxWindows || cost > remaining)
            {
                return false;
            }

            selected.Add(index);
            remaining -= cost;
            return true;
        }
    }

    // A verb may be generic in "what decision did they make" but substantive in
    // "what did they decide to make".
    private static string? DecisionAction(IReadOnlyList<string> terms)
    {
        for (var i = 0; i + 2 < terms.Count; i++)
        {
            if (terms[i + 1] == "to" && terms[i] is "decide" or "decides" or "decided" or "deciding")
            {
                return terms[i + 2];
            }
        }

        return null;
    }

    private sealed class Passage
    {
        public Passage(int[] indices, IReadOnlyList<TranscriptWindow> windows)
        {
            Indices = indices;
            var first = windows[indices[0]];
            var last = windows[indices[^1]];
            Window = first with
            {
                LastSegment = last.LastSegment,
                End = last.End,
                Text = string.Join(' ', indices.Select(index => windows[index].Text)),
            };
        }

        public int[] Indices { get; }

        public TranscriptWindow Window { get; }
    }
}
