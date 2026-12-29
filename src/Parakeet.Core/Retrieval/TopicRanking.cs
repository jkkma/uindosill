using System.Globalization;
using System.Text;

namespace Parakeet.Core.Retrieval;

/// <summary>
/// Scores concepts rather than counting matched tokens. Inflections share document frequency
/// and contribute once. A common match is weak support, but never subtracts from a rare one.
/// </summary>
internal static class TopicRanking
{
    internal sealed record Match(int Index, Dictionary<string, double> Contributions)
    {
        public double Score { get; } = Contributions.Values.Sum();
    }

    public static Match[] Score(IReadOnlyList<TranscriptWindow> windows, TopicQuery query)
    {
        if (query.Terms.Length == 0)
        {
            return [];
        }

        var documents = windows.Select(window => SearchTokenizer.IndexTerms(window.SearchText)).ToArray();
        var vocabulary = documents.SelectMany(tokens => tokens).ToHashSet(StringComparer.Ordinal);
        var averageLength = Math.Max(1, documents.Average(tokens => tokens.Count));
        var aliases = Aliases(query, vocabulary);
        var compounds = FindSplitCompounds(query, vocabulary);
        var counts = documents.Select(CountMatches).ToArray();
        var subject = SearchTokenizer.Tokenize(query.Subject ?? "").ToHashSet(StringComparer.Ordinal);
        var topical = query.Terms.Any(term => !subject.Contains(term) && term != "decision");
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var term in query.Terms)
        {
            var df = counts.Count(document => document.ContainsKey(term));
            var idf = Math.Log(1 + ((documents.Length - df + 0.5) / (df + 0.5)));
            weights[term] = (0.25 + idf) * (term == "decision" && topical ? 0.55 : 1);
        }

        var matches = new List<Match>();
        for (var index = 0; index < documents.Length; index++)
        {
            var count = counts[index];
            // A different decision or the named speaker alone cannot anchor a new topic.
            if (count.Count == 0 || (topical && count.Keys.All(term => term == "decision" || subject.Contains(term))))
            {
                continue;
            }

            var contributions = new Dictionary<string, double>(StringComparer.Ordinal);
            var length = 0.25 + (0.75 * documents[index].Count / averageLength);
            foreach (var (term, (frequency, confidence)) in count)
            {
                // Blend binary concept coverage with BM25 saturation. One strong mention in a
                // dense minute should compete with the same word repeated in a short aside.
                var tf = (frequency * 2.2) / (frequency + (1.2 * length));
                contributions[term] = weights[term] * confidence * (0.75 + (0.25 * tf));
            }

            matches.Add(new Match(index, contributions));
        }

        if (matches.Count < 2)
        {
            return [.. matches];
        }

        // Do not fill spare slots with e.g. every occurrence of "remake" when one passage
        // says "Silverfall remake". Keep weaker hits that add a distinct facet of the query.
        var best = matches.MaxBy(match => match.Score)!;
        return [.. matches.Where(match => match.Score >= 0.28 * best.Score
            || match.Contributions.Keys.Except(best.Contributions.Keys).Any())];

        Dictionary<string, (int Count, double Confidence)> CountMatches(IReadOnlyList<string> tokens)
        {
            var result = new Dictionary<string, (int, double)>(StringComparer.Ordinal);
            for (var i = 0; i < tokens.Count; i++)
            {
                Add(tokens[i], 1);
                if (i > 0 && compounds.Count != 0
                    && compounds.TryGetValue((tokens[i - 1], tokens[i]), out var compound))
                {
                    Add(compound, 0.9);
                }
            }
            return result;

            void Add(string token, double weight)
            {
                if (!aliases.TryGetValue(token, out var forms))
                {
                    return;
                }
                foreach (var (term, confidence) in forms)
                {
                    var (count, bestConfidence) = result.GetValueOrDefault(term);
                    result[term] = (count + 1, Math.Max(bestConfidence, confidence * weight));
                }
            }
        }
    }

    private static Dictionary<(string Left, string Right), string> FindSplitCompounds(
        TopicQuery query, HashSet<string> vocabulary)
    {
        // Only query terms can match a joined pair. Find their possible splits once
        // using the existing vocabulary, so matching adjacent transcript words creates
        // no temporary strings and keeps the same exact-word and adjacency rules.
        var compounds = new Dictionary<(string, string), string>();
        var words = vocabulary.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var term in query.Terms)
        {
            if (term.Length is < 6 or > 128)
            {
                continue;
            }

            var text = term.AsSpan();
            for (var split = 2; split <= text.Length - 2; split++)
            {
                if (words.TryGetValue(text[..split], out var left)
                    && words.TryGetValue(text[split..], out var right)
                    && CanJoin(left, right))
                {
                    compounds[(left, right)] = term;
                }
            }
        }

        return compounds;
    }

    /// <summary>Greedy selection rewards unanswered terms and discounts a region once it
    /// already has an anchor. No fixed passage boundary determines which matches compete.</summary>
    public static IEnumerable<int> Rank(IReadOnlyList<TranscriptWindow> windows, Match[] matches)
    {
        var remaining = matches.ToList();
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var near = new HashSet<int>();
        var neighbours = matches.ToDictionary(match => match.Index);
        var support = matches.ToDictionary(match => match.Index, match =>
            Math.Max(Complement(match, match.Index - 1), Complement(match, match.Index + 1)));
        while (remaining.Count != 0)
        {
            var best = remaining.MaxBy(Priority)!; // Stable time order breaks ties.
            remaining.Remove(best);
            covered.UnionWith(best.Contributions.Keys);
            yield return best.Index;
            foreach (var candidate in remaining)
            {
                if ((windows[candidate.Index].Start - windows[best.Index].Start).Duration() < TimeSpan.FromMinutes(3))
                {
                    near.Add(candidate.Index);
                }
            }
        }

        double Priority(Match match)
        {
            var gain = match.Contributions.Where(pair => !covered.Contains(pair.Key)).Sum(pair => pair.Value);
            return (near.Contains(match.Index) ? 0.55 : 1) * (match.Score + (0.25 * support[match.Index])) + gain;
        }

        double Complement(Match anchor, int other)
        {
            if (!neighbours.TryGetValue(other, out var neighbour)
                || windows[Math.Max(anchor.Index, other)].Start - windows[Math.Min(anchor.Index, other)].End
                    > TimeSpan.FromMinutes(1))
            {
                return 0;
            }
            return neighbour.Contributions.Where(pair => !anchor.Contributions.ContainsKey(pair.Key)).Sum(pair => pair.Value);
        }
    }

    // Each alias maps back to its original concept. Inexact spellings never change source text,
    // quotation checks, or numeric tokens. Split and merged compounds require adjacency.
    private static Dictionary<string, Dictionary<string, double>> Aliases(TopicQuery query, HashSet<string> vocabulary)
    {
        var aliases = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
        foreach (var term in query.Terms)
        {
            Register(term, term, 1);
            if (term == "decision")
            {
                foreach (var word in TopicQuery.DecisionTerms)
                {
                    Register(word, term, 1);
                }
                continue;
            }

            if (!IsWord(term) || term.Length < 4)
            {
                continue;
            }

            var folded = Fold(term);
            var forms = Roots(folded).ToHashSet(StringComparer.Ordinal);
            var typos = new List<string>();
            var found = vocabulary.Contains(term);
            foreach (var word in vocabulary)
            {
                if (word == term || Math.Abs(word.Length - term.Length) > 4 || !IsWord(word))
                {
                    continue;
                }
                var candidate = Fold(word);
                if (candidate == folded || Roots(candidate).Any(forms.Contains))
                {
                    Register(word, term, candidate == folded ? 0.94 : 0.88);
                    found = true;
                }
                else if (!found && folded.Length >= 7 && candidate.Length >= 6
                    && folded[0] == candidate[0] && OneEditApart(folded, candidate))
                {
                    typos.Add(word);
                }
            }

            if (!found && typos.Count == 1)
            {
                Register(typos[0], term, 0.6);
            }
        }

        for (var i = 1; i < query.Tokens.Count; i++)
        {
            var left = query.Tokens[i - 1];
            var right = query.Tokens[i];
            if (!CanJoin(left, right) || !query.Terms.Contains(left) || !query.Terms.Contains(right))
            {
                continue;
            }
            Register(left + right, left, 0.9);
            Register(left + right, right, 0.9);
        }
        return aliases;

        void Register(string word, string term, double confidence)
        {
            if (!aliases.TryGetValue(word, out var forms))
            {
                aliases[word] = forms = new Dictionary<string, double>(StringComparer.Ordinal);
            }
            forms[term] = Math.Max(forms.GetValueOrDefault(term), confidence);
        }
    }

    private static bool CanJoin(string left, string right) =>
        left.Length >= 2 && right.Length >= 2 && left.Length + right.Length >= 6 && IsWord(left) && IsWord(right);

    private static bool IsWord(string text) => text.Length is > 0 and <= 64
        && text.All(c => c <= '\u024F' && char.IsLetter(c));

    private static string Fold(string text) => text.All(char.IsAscii)
        ? text
        : string.Concat(text.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));

    private static IEnumerable<string> Roots(string word)
    {
        yield return word;
        if (word.Length >= 5 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal))
        {
            yield return word[..^1];
        }
        if (word.Length >= 6 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            yield return word[..^3] + "y";
        }
        if (word.Length >= 6 && word.EndsWith("es", StringComparison.Ordinal)
            && (word[^3] is 's' or 'x' or 'z' || word[..^2].EndsWith("ch", StringComparison.Ordinal)
                || word[..^2].EndsWith("sh", StringComparison.Ordinal)))
        {
            yield return word[..^2];
        }

        var suffix = word.EndsWith("ing", StringComparison.Ordinal) ? 3
            : word.EndsWith("ed", StringComparison.Ordinal) ? 2 : 0;
        if (suffix > 0 && word.Length - suffix >= 4)
        {
            var stem = word[..^suffix];
            yield return stem;
            yield return stem + "e";
            if (stem.Length > 4 && stem[^1] == stem[^2])
            {
                yield return stem[..^1];
            }
        }
    }

    private static bool OneEditApart(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (Math.Abs(left.Length - right.Length) > 1)
        {
            return false;
        }
        var prefix = left.CommonPrefixLength(right);
        left = left[prefix..];
        right = right[prefix..];
        if (left.Length != right.Length)
        {
            return left.Length > right.Length ? left[1..].SequenceEqual(right) : left.SequenceEqual(right[1..]);
        }
        return left.Length > 0 && (left[1..].SequenceEqual(right[1..])
            || (left.Length > 1 && left[0] == right[1] && left[1] == right[0] && left[2..].SequenceEqual(right[2..])));
    }
}
