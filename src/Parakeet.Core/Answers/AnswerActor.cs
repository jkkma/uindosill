using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Answers;

/// <summary>Finds a conservative speaker reference for an answer about an actor.</summary>
public static class AnswerActor
{
    private static readonly char[] Stops = ['.', '!', ';', '\n', '\r'];

    private static readonly HashSet<string> UncertainWords =
    [
        "if", "unless", "maybe", "perhaps", "probably", "allegedly", "reportedly",
        "not", "never", "neither", "nor", "instead", "but",
    ];

    private static readonly HashSet<string> TimeWords =
    [
        "start", "beginning", "opening", "initial", "initially", "first", "originally",
        "end", "last", "final", "finally", "early", "later", "earlier", "afterward", "afterwards",
        "today", "yesterday", "tomorrow", "person",
    ];

    private static readonly string[] Opening = ["at the start", "at the beginning", "at first", "initially", "originally"];
    private static readonly string[] Closing = ["at the end", "later", "finally", "afterward", "afterwards"];

    /// <summary>
    /// Carries a name forward only when the answer names that actor and its checked citations
    /// support the same action. A narrator's label alone does not answer who acted.
    /// </summary>
    public static (string Label, string Name)? Resolve(string question, TranscriptDocument transcript,
        IReadOnlyDictionary<string, string>? names, IReadOnlyList<ResolvedBullet> checkedClaims,
        ResolvedBullet? lead)
    {
        var predicate = QuestionRouter.ActorPredicate(SearchTokenizer.Tokenize(question));
        if (string.IsNullOrEmpty(predicate) || checkedClaims.Count == 0)
        {
            return null;
        }

        var people = transcript.Segments.SelectMany(segment => segment.Words.Select(word => word.Speaker)
                .Prepend(segment.Speaker)).OfType<string>().Where(label => !string.IsNullOrWhiteSpace(label))
            .Distinct(StringComparer.Ordinal)
            .Select(label => (Label: label, Name: names?.GetValueOrDefault(label) ?? label))
            .ToArray();
        var originalNames = UniqueNames(people.Select(person => (person.Label, person.Label)));
        var displayNames = UniqueNames(people.Select(person => (person.Name, person.Label)));
        var topics = TopicQuery.Parse(question, hasReferences: true).Terms
            .Where(term => term != predicate && !TimeWords.Contains(term)).ToArray();
        var oppositeTime = HasTime(question, Opening) ? Closing : HasTime(question, Closing) ? Opening : [];

        var sourced = checkedClaims.Select(claim => (Claim: claim, Actors: ActorsInEvidence(claim))).ToArray();
        var actors = sourced.SelectMany(item => item.Actors).Distinct().ToArray();
        if (actors is not [var actor])
        {
            return null;
        }

        var actorName = SearchTokenizer.Tokenize(actor.Name);
        var namedInCheckedClaim = sourced.Any(item => item.Actors.Contains(actor)
            && HasAction(item.Claim.Bullet.Text, actorName, predicate, oppositeTime));
        // An uncited lead stays uncited and its prose is not saved. Its name can identify a
        // follow-up subject only when a checked bullet supports that action and actor independently.
        var corroboratedLead = lead is { Bullet.IsUncited: true, HasUnverifiedTime: false, HasSupportCaveat: false,
                HasUnverifiedOrdinaryQuote: false, Bullet.Quote: null }
            && HasAction(lead.Bullet.Text, actorName, predicate, oppositeTime);
        return namedInCheckedClaim || corroboratedLead ? actor : null;

        (string Label, string Name)[] ActorsInEvidence(ResolvedBullet claim)
        {
            var runs = claim.Citations.Where(citation => citation.Check.CanAnchor && citation.Check.ShownToModel == true)
                .SelectMany(citation => CitationValidator.SpokenRuns(transcript,
                    citation.Citation.StartSegment!.Value, citation.Citation.EndSegment!.Value)).Distinct().ToArray();
            return people.Where(person =>
            {
                var raw = SearchTokenizer.Normalize(person.Label);
                var display = SearchTokenizer.Normalize(person.Name);
                return runs.Any(run =>
                    (originalNames.GetValueOrDefault(raw) == person.Label
                        && HasAction(run.Text, SearchTokenizer.Tokenize(raw), predicate, oppositeTime, topics))
                    || (!originalNames.ContainsKey(display) && displayNames.GetValueOrDefault(display) == person.Label
                        && HasAction(run.Text, SearchTokenizer.Tokenize(display), predicate, oppositeTime, topics))
                    || (run.Speaker == person.Label
                        && (HasAction(run.Text, ["i"], predicate, oppositeTime, topics)
                            || HasAction(run.Text, ["we"], predicate, oppositeTime, topics))));
            }).ToArray();
        }
    }

    private static Dictionary<string, string> UniqueNames(IEnumerable<(string Name, string Label)> people) =>
        people.GroupBy(person => SearchTokenizer.Normalize(person.Name), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0 && group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Label, StringComparer.Ordinal);

    private static bool HasAction(string text, IReadOnlyList<string> subject, string predicate,
        IReadOnlyList<string> oppositeTime, IReadOnlyList<string>? topics = null)
    {
        // Require a simple affirmative subject–verb clause. Passive, indirect, conditional and
        // quoted wording may be useful for the answer, but does not establish a speaker here.
        if (text.IndexOfAny(['"', '“', '”', '«', '»', '‘', '?']) >= 0 || AnswerParser.FindQuoteSpans(text).Any())
        {
            return false;
        }

        foreach (var sentence in text.Split(Stops, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (sentence.StartsWith('\''))
            {
                continue;
            }

            var comma = sentence.IndexOf(',');
            var clause = comma > 0 && (Opening.Contains(SearchTokenizer.Normalize(sentence[..comma]))
                || Closing.Contains(SearchTokenizer.Normalize(sentence[..comma]))) ? sentence[(comma + 1)..] : sentence;
            var tokens = SearchTokenizer.Tokenize(clause);
            if (tokens.Count > subject.Count && tokens[subject.Count] == predicate
                && tokens.Take(subject.Count).SequenceEqual(subject) && !tokens.Any(UncertainWords.Contains)
                && tokens.All(token => token is not ("didn" or "doesn" or "don" or "isn" or "wasn" or "weren"))
                && (topics is null || topics.All(tokens.Contains)) && !HasTime(sentence, oppositeTime))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTime(string text, IReadOnlyList<string> phrases) =>
        phrases.Any(phrase => SearchTokenizer.ContainsNormalized(text, phrase));
}
