namespace Parakeet.Core.Retrieval;

/// <summary>Keeps just the terms that appear in at least half of the routing windows.</summary>
public sealed class QuestionRoutingVocabulary
{
    private readonly HashSet<string> _ubiquitousTerms = new(StringComparer.Ordinal);

    public QuestionRoutingVocabulary(IReadOnlyList<TranscriptWindow> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);

        var documentFrequencies = new Dictionary<string, int>(StringComparer.Ordinal);
        var windowTerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var window in windows)
        {
            windowTerms.UnionWith(SearchTokenizer.IndexTerms(window.SearchText));
            foreach (var term in windowTerms)
            {
                documentFrequencies[term] = documentFrequencies.GetValueOrDefault(term) + 1;
            }
            windowTerms.Clear();
        }

        var threshold = (windows.Count / 2) + (windows.Count % 2);
        foreach (var (term, frequency) in documentFrequencies)
        {
            if (frequency >= threshold)
            {
                _ubiquitousTerms.Add(term);
            }
        }
    }

    public bool EveryTermIsUbiquitous(string query)
    {
        var terms = SearchTokenizer.QueryTerms(query);
        return terms.Count > 0 && terms.All(_ubiquitousTerms.Contains);
    }
}
