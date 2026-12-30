using System.Text.RegularExpressions;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Answers;

/// <summary>Locates an explicit reported amount or change within one raw source passage.</summary>
internal static partial class ReportedMetricCitation
{
    private const string Subject = @"(?:(?<entity>[\p{L}][\p{L}\p{M} -]*)['’]s\s+)?(?<metric>[\p{L}][\p{L}\p{M} -]*?)";
    private const string Money = @"[+\-]?[$€£][0-9]+(?:\.[0-9]+)?";
    private const string Percent = @"[0-9]+(?:\.[0-9]+)?%";
    private const string Basis = @"(?<basis>\s+in\s+(?:(?:both\s+)?reported\s+and\s+constant|reported|constant)\s+currency)?";
    private const RegexOptions Syntax = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    [GeneratedRegex(@"^" + Subject + @"\s+(?:is|was|were)\s+(?<amount>" + Money + @")"
        + @"(?:\s*,\s*(?:(?<direction>up|down)\s+(?<rate>" + Percent + @")|representing\s+an?\s+(?<rate>"
        + Percent + @")\s+(?<direction>increase|decrease))" + Basis + @")?\s*\.?$", Syntax)]
    private static partial Regex AmountAndChange();

    [GeneratedRegex(@"^(?:the\s+)?(?<direction>growth|increase|decline|decrease)\s+in\s+" + Subject
        + @"\s+(?:is|was|were)\s+(?<rate>" + Percent + @")" + Basis + @"\s*\.?$", Syntax)]
    private static partial Regex Change();

    [GeneratedRegex(@"\b(?:i|we)\s+will\s+(?:start|begin)\s+with\s+(?:the\s+)?(?:results|figures)\s+at\s+"
        + @"(?:the\s+)?(?<entity>[\p{L}][\p{L}\p{M} -]*?)\s+level(?=\s+and\b|[.!?]|$)", Syntax)]
    private static partial Regex ReportingScope();

    public static Citation? Locate(AnswerBullet bullet, string question, TranscriptDocument transcript, TranscriptWindow passage)
    {
        if (bullet.Label is not null || bullet.HasUncheckedQuotedText || bullet.VerbatimQuotes.Any()
            || ReadMetric(bullet.Text) is not { } claim || !SearchTokenizer.ContainsNormalized(question, claim.Name)
            || claim.Entity is not null && !SearchTokenizer.ContainsNormalized(question, claim.Entity))
        {
            return null;
        }

        // A metric and its amounts must agree as a statement. Finding independent numbers or
        // keywords scattered through the passage cannot establish what those numbers measure.
        (int First, int Last)? match = null;
        var previous = Array.Empty<CitationValidator.SpokenRun>();
        for (var id = passage.FirstSegment; id <= passage.LastSegment; id++)
        {
            var segment = transcript.Segments[id - 1];
            var runs = segment.Words.Any(word => word.IsReplacement)
                ? [] : CitationValidator.SpokenRuns(transcript, id, id).ToArray();
            foreach (var run in runs)
            {
                foreach (var sentence in Sentences(run.Text))
                {
                    if (!Consider(sentence, run.Speaker, id, id))
                    {
                        return null;
                    }
                }
            }

            // A sentence may continue into its next recognition segment. Join only adjacent
            // compatible speech, and only when the first segment leaves the sentence open.
            if (previous is [var before] && runs is [var after] && before.Speaker == after.Speaker
                && IsContinuous(id) && !EndsStatement(before.Text))
            {
                var continuation = Sentences(before.Text).Last() + " " + Sentences(after.Text).First();
                if (!Consider(continuation, after.Speaker, id - 1, id))
                {
                    return null;
                }
            }

            previous = runs;
        }

        return match is { } range ? Citation.Parse(range.First == range.Last
            ? FormattableString.Invariant($"S{range.First}") : FormattableString.Invariant($"S{range.First}-S{range.Last}")) : null;

        bool Consider(string sentence, string? speaker, int first, int last)
        {
            if (ReadMetric(sentence) is not { } source || source.Name != claim.Name
                || claim.Amount is not null && claim.Amount != source.Amount
                || claim.Rate is not null && (claim.Rate != source.Rate || claim.Direction != source.Direction
                    || claim.Basis != source.Basis))
            {
                return true;
            }

            if (claim.Entity != source.Entity)
            {
                if (source.Entity is not null || claim.Entity is null || speaker is null || first <= passage.FirstSegment
                    || !IsContinuous(first) || transcript.Segments[first - 2].Words.Any(word => word.IsReplacement)
                    || !CitationValidator.SpokenRuns(transcript, first - 1, first - 1).Any(run => run.Speaker == speaker
                        && ReportingScope().Matches(run.Text).Any(scope => Normalize(scope.Groups["entity"].Value) == claim.Entity)))
                {
                    return true;
                }

                // The preceding introduction supplies the entity. Its spoken interval is part
                // of the evidence for a claim that names that entity.
                first--;
            }

            if (match is { } earlier && earlier != (first, last))
            {
                return false;
            }

            match = (first, last);
            return true;
        }

        bool IsContinuous(int next) => transcript.Segments[next - 1].Start - transcript.Segments[next - 2].End
            <= TimeSpan.FromSeconds(2);
    }

    private sealed record Metric(string Name, string? Entity, string? Amount, string? Rate, string? Direction, string Basis);

    private static Metric? ReadMetric(string text)
    {
        var sentence = Normalize(ClaimSupport.NormalizeMetricQuantities(text));
        var match = AmountAndChange().Match(sentence);
        if (!match.Success)
        {
            match = Change().Match(sentence);
        }

        if (!match.Success)
        {
            return null;
        }

        var direction = Value("direction") switch
        {
            "growth" or "increase" => "up",
            "decline" or "decrease" => "down",
            var written => written,
        };
        var basis = match.Groups["basis"].Value.Trim().Replace("in both ", "in ", StringComparison.Ordinal);
        return new Metric(match.Groups["metric"].Value, Value("entity"), Value("amount"), Value("rate"), direction, basis);

        string? Value(string group) => match.Groups[group].Success ? match.Groups[group].Value : null;
    }

    private static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null,
        StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant().Replace('−', '-').Replace('’', '\'');

    private static bool EndsStatement(string text) => text.TrimEnd()[^1] is '.' or '!' or '?';

    private static IEnumerable<string> Sentences(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var start = 0;
        for (var index = 0; index < words.Length; index++)
        {
            if (index == words.Length - 1 || SentenceSplitter.EndsSentence(words[index], words[index + 1]))
            {
                yield return string.Join(' ', words.AsSpan(start, index - start + 1).ToArray());
                start = index + 1;
            }
        }
    }
}
