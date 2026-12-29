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

    /// <summary>
    /// Select in relevance order, budget whole windows, then present the chosen evidence in
    /// chronological order. A matching window too large to fit is distinct from a lexical miss.
    /// </summary>
    public static IReadOnlyList<TranscriptWindow> Select(
        IReadOnlyList<TranscriptWindow> cover, string question, int budgetChars, int maxWindows = 12,
        IReadOnlyList<IReadOnlyList<TranscriptWindow>>? referenceGroups = null, Func<string, int>? measureText = null,
        IReadOnlyList<TranscriptWindow>? additionalSpeakerWindows = null, Func<TranscriptWindow, int>? speakerRelevance = null) =>
        SelectRanked(cover, question, budgetChars, maxWindows, referenceGroups, measureText,
            additionalSpeakerWindows, speakerRelevance).OrderBy(window => window.Start)
            .ThenBy(window => window.FirstSegment).ToArray();

    // This order matters for both prompt shrinkage and rank-based evaluation. Complete
    // references and direct anchors reserve their places before any context is expanded.
    internal static IReadOnlyList<TranscriptWindow> SelectRanked(
        IReadOnlyList<TranscriptWindow> cover, string question, int budgetChars, int maxWindows,
        IReadOnlyList<IReadOnlyList<TranscriptWindow>>? referenceGroups, Func<string, int>? measureText,
        IReadOnlyList<TranscriptWindow>? additionalSpeakerWindows, Func<TranscriptWindow, int>? speakerRelevance,
        IReadOnlyList<TranscriptWindow>? semanticMatches = null)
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
        var query = TopicQuery.Parse(question, hasReferences);
        var matches = TopicRanking.Score(windows, query);
        var lexical = TopicRanking.Rank(windows, matches);
        if (SearchTokenizer.Tokenize(query.Subject ?? "") is ["speaker", var id] && id.All(char.IsDigit))
        {
            // Only an explicit numbered subject can consult diarisation metadata. It can
            // prefer a matching topic but cannot supply a hit for a missing topic.
            bool Attributed(int index) => windows[index].NumberedSpeakers?.Split(' ').Contains(id) == true;
            lexical = query.Terms.Length == 0
                ? Enumerable.Range(0, windows.Length).Where(Attributed)
                : lexical.OrderByDescending(Attributed);
        }
        var anchors = semanticMatches is { Count: > 0 } && query.Terms.Length > 0
            ? SemanticWindowIndex.Fuse(windows, lexical, semanticMatches, maxWindows)
            : lexical;
        var speakerPriority = windows.Select(window => speakerRelevance?.Invoke(window) ?? 0).ToArray();
        var costs = windows.Select(window =>
            (long)(measureText?.Invoke(window.Text) ?? window.Text.Length) + window.CitationId.Length + 4).ToArray();

        // Contextual selection traverses all anchors before its direct pass. Cache the greedy ranking once.
        if (ReferenceEquals(anchors, lexical) && (hasReferences || speakerRelevance is not null))
        {
            anchors = anchors.ToArray();
        }

        var referenced = new HashSet<int>();
        var selected = new HashSet<int>();
        var priority = new List<int>();
        long remaining = budgetChars;

        if (hasReferences)
        {
            referenced.UnionWith(groups.SelectMany(group => group));
            var fresh = newSpeech.Concat(anchors).Where(index => !referenced.Contains(index)).Distinct().ToArray();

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
                foreach (var index in referenced.OrderByDescending(index => speakerPriority[index]).ThenBy(index => index))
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

        // A new topic can still refer to a prior speaker. Reserve their strongest supporting
        // passage first, and keep indirect reports by other speakers eligible as evidence.
        if (speakerRelevance is not null)
        {
            anchors.Where(index => speakerPriority[index] > 0).OrderByDescending(index => speakerPriority[index]).Any(TryAdd);
        }

        var direct = new List<int>();
        var anyMatch = false;
        foreach (var index in anchors)
        {
            anyMatch = true;
            if (TryAdd(index))
            {
                direct.Add(index);
            }
            if (selected.Count == maxWindows)
            {
                break;
            }
        }

        if (selected.Count == 0 && !hasReferences && !anyMatch)
        {
            return [];
        }

        // Grow a layer around every direct hit before adding a second layer anywhere.
        // A five-minute block and one boundary turn limit contextual expansion only.
        // Crossing that boundary never disqualifies a direct match.
        var frontiers = direct.SelectMany(anchor => new[] { (Anchor: anchor, Step: 1), (Anchor: anchor, Step: -1) }).ToList();
        for (var depth = 1; frontiers.Count > 0 && selected.Count < maxWindows; depth++)
        {
            frontiers.RemoveAll(frontier =>
            {
                var (anchor, step) = frontier;
                var index = anchor + step * depth;
                var previous = index - step;
                if (index < 0 || index >= windows.Length || Block(previous) != Block(anchor))
                {
                    return true;
                }

                var earlier = windows[Math.Min(index, previous)];
                var later = windows[Math.Max(index, previous)];
                var gap = later.Start - earlier.End;
                return gap > TimeSpan.FromSeconds(BoundarySeconds)
                    || (gap > TimeSpan.FromSeconds(10) && !IsContinuation(later.SearchText))
                    || !TryAdd(index);
            });
        }

        long Block(int index) => (long)Math.Floor(windows[index].Start.TotalSeconds / PassageSeconds);

        if (selected.Count == 0)
        {
            throw new InvalidOperationException(
                "Matching transcript evidence exceeds the answer's character budget. "
                + "Split the oversized transcript window or read the whole transcript.");
        }

        return SelectedWindows();

        TranscriptWindow[] SelectedWindows() => priority.Select(index => windows[index]).ToArray();

        bool TryAddGroup(IEnumerable<int> group)
        {
            var additions = group.Where(index => !selected.Contains(index)).ToArray();
            var cost = additions.Sum(index => costs[index]);
            if (additions.Length > maxWindows - selected.Count || cost > remaining)
            {
                return false;
            }

            selected.UnionWith(additions);
            priority.AddRange(additions);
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
            priority.Add(index);
            remaining -= cost;
            return true;
        }
    }

    private static bool IsContinuation(string text) => SearchTokenizer.Tokenize(text).FirstOrDefault() is
        "it" or "its" or "this" or "that" or "these" or "those" or "they" or "their" or "he" or "she"
        or "his" or "her" or "so" or "because" or "but" or "and" or "however" or "instead" or "actually";
}
