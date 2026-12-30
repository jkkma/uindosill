using System.Globalization;
using System.Text.RegularExpressions;
using static Parakeet.Core.Answers.CitationValidator;

namespace Parakeet.Core.Answers;

/// <summary>Detects a few concrete mismatches in otherwise citable prose.</summary>
internal static partial class ClaimSupport
{
    [GeneratedRegex(@"\b(?<subject>[\p{L}\p{M}]+)\s+(?:(?:was|is|were|got)\s+)?(?<not>not\s+)?(?<decision>approved|accepted|rejected|denied)\b(?=$|[.,!?;:]|\s+(?:unanimously|formally|yesterday|today|despite)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Decision();

    [GeneratedRegex(@"\b(?<subject>we|they|he|she|it|you|I)\s+(?<verb>will|can|did|does|should|would)\s+(?<not>not\s+)?(?<rest>[\p{L}]+\s+[\p{L}]+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NegatedClause();

    private const string AttributionVerbs =
        @"\s+(?:said|stated|asked|replied|noted|explained|reported|confirmed|added|mentioned|announced|clarified)\b";

    [GeneratedRegex(@"^(?<speaker>Speaker\s+\d+|\p{Lu}[\p{L}\p{M}'’-]+(?:\s+\p{Lu}[\p{L}\p{M}'’-]+){0,2})" + AttributionVerbs,
        RegexOptions.CultureInvariant)]
    private static partial Regex Attribution();

    [GeneratedRegex(AttributionVerbs, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AttributionVerb();

    [GeneratedRegex(@"^Speaker\s+\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NumberedSpeaker();

    [GeneratedRegex(@"\bSpeaker\s+\d+\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NumberedSpeakerReference();

    [GeneratedRegex(@"(?<![\p{L}\p{M}\p{Nd}.,])(?<sign>[+\-−])?(?<currency>[$€£])?(?<signAfter>[+\-−])?\s*"
        + @"(?<number>[0-9]{1,3}(?:[,\u00A0\u202F][0-9]{3})+(?:\.[0-9]+)?|[0-9]+(?:\.[0-9]+)?)"
        + @"(?:\s+(?<scale>thousand|million|billion)\b)?"
        + @"(?:\s*(?<unit>%|percent\b|per\s+cent\b|dollars?\b|euros?\b|pounds\s+sterling\b))?"
        + @"(?![\p{L}\p{M}\p{Nd}]|[.,][0-9])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CommonQuantity();

    [GeneratedRegex(@"\b(?:zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|hundred|thousand|million|billion|first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth|eleventh|twelfth|[a-z]+teenth|twentieth|thirtieth)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberWord();

    private const string Month = @"(?<month>Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:t(?:ember)?)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)";
    private const string Day = @"(?<day>[0-9]{1,2})(?:st|nd|rd|th)?";

    [GeneratedRegex(@"\b(?:" + Month + @"\.?\s+(?:the\s+)?" + Day
        + "|" + Day + @"\s+(?:of\s+)?" + Month + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedDate();

    [GeneratedRegex(@"(?<![0-9])(?:(?<year>[0-9]{4})[-/])?(?<first>[0-9]{1,2})(?<separator>[-/])(?<second>[0-9]{1,2})(?![0-9])",
        RegexOptions.CultureInvariant)]
    private static partial Regex NumericDate();

    private static readonly string[] MonthNames = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    public static string? FindCaveat(AnswerBullet bullet, SpokenRun[] speech,
        IReadOnlyDictionary<string, string>? speakerNames)
    {
        if (speech.Length == 0)
        {
            return null;
        }

        var body = OutsideQuotes(bullet.Text).TrimStart();
        var identities = speech.Select(run => run.Speaker).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (speakerNames is not null)
        {
            identities.UnionWith(speakerNames.Keys);
            identities.UnionWith(speakerNames.Values.Where(name => !string.IsNullOrWhiteSpace(name)));
        }

        var verb = AttributionVerb().Match(body);
        var prefix = verb.Success ? body[..verb.Index] : "";
        var label = bullet.Label ?? "";
        var labeledSpeaker = identities.Contains(label) || NumberedSpeaker().IsMatch(label);
        var prefixedSpeaker = identities.Contains(prefix) || NumberedSpeaker().IsMatch(prefix);
        var asserted = prefixedSpeaker ? prefix : labeledSpeaker ? label : Attribution().Match(body).Groups["speaker"].Value;
        if (asserted.Length > 0 && asserted is not ("They" or "He" or "She" or "It" or "We" or "You" or "Someone" or "Everyone"))
        {
            var quotes = bullet.VerbatimQuotes.ToArray();
            var speakers = speech.Where(run => quotes.Length == 0 || quotes.Any(quote => ContainsNormalized(run.Text, quote)))
                .Select(run => run.Speaker).Distinct(StringComparer.Ordinal).ToArray();
            if (speakers is [string known] && !MatchesSpeaker(known, asserted, speakerNames)
                && (NumberedSpeaker().IsMatch(asserted)
                    || !ContainsNormalized(string.Join(' ', speech.Select(run => run.Text)), asserted)))
            {
                return "The stated speaker differs from the speaker identified in the cited transcript.";
            }
        }

        // Attribute by the original labels, then exclude only recognized speaker metadata
        // from prose checks. Numbers in ordinary topics and in the rest of the claim still count.
        var prose = (labeledSpeaker ? "" : OutsideQuotes(label) + ": ")
            + (prefixedSpeaker ? body[verb.Index..] : body);
        if (HasOppositeDecision(prose, speech) || HasOppositeClause(prose, speech))
        {
            return "The claim conflicts with wording in its cited transcript.";
        }

        var claimDates = NamedDate().Matches(prose);
        if (claimDates.Count > 0)
        {
            var sourceDates = speech.SelectMany(run => NamedDate().Matches(run.Text)).Select(DateKey).ToHashSet();
            if (claimDates.Select(DateKey).Any(date => !sourceDates.Contains(date)
                && !speech.Any(run => MayExpressSameDate(run.Text, date))))
            {
                return "A date in the claim could not be matched in the cited transcript.";
            }
        }

        var quantities = Quantities(NumberedSpeakerReference().Replace(prose, " "));
        var sourceQuantities = speech.SelectMany(run => Quantities(run.Text)).ToHashSet(StringComparer.Ordinal);
        // Some transcripts spell numbers out. Leave a potential word-to-digit paraphrase to
        // the reader when the cited speech has no comparable digit form.
        if (sourceQuantities.Count == 0 && speech.Any(run => NumberWord().IsMatch(run.Text)))
        {
            return null;
        }

        return quantities.Any(quantity => !sourceQuantities.Contains(quantity))
            ? "A number or amount in the claim could not be matched in the cited transcript."
            : null;
    }

    private static bool MatchesSpeaker(string speaker, string asserted, IReadOnlyDictionary<string, string>? names) =>
        string.Equals(speaker, asserted, StringComparison.OrdinalIgnoreCase)
        || (names is not null && names.TryGetValue(speaker, out var displayed)
            && string.Equals(displayed, asserted, StringComparison.OrdinalIgnoreCase));

    private static (string Month, int Day) DateKey(Match date) =>
        (date.Groups["month"].Value[..3].ToLowerInvariant(),
            int.Parse(date.Groups["day"].Value, System.Globalization.CultureInfo.InvariantCulture));

    private static bool MayExpressSameDate(string speech, (string Month, int Day) date)
    {
        if (speech.Contains(date.Month, StringComparison.OrdinalIgnoreCase)
            && NumberWord().IsMatch(speech))
        {
            return true;
        }

        var monthNumber = Array.IndexOf(MonthNames, date.Month) + 1;
        foreach (Match numericDate in NumericDate().Matches(speech))
        {
            var first = int.Parse(numericDate.Groups["first"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var second = int.Parse(numericDate.Groups["second"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var hasYear = numericDate.Groups["year"].Success;
            if ((hasYear || numericDate.Groups["separator"].Value == "/")
                && (first == monthNumber && second == date.Day || !hasYear && second == monthNumber && first == date.Day))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> Quantities(string text)
    {
        text = VerbatimText.FoldWidth(text);
        text = NamedDate().Replace(VerbatimText.Clock().Replace(text, " "), " ");
        text = CommonQuantity().Replace(text, match => FormatQuantity(match));
        return VerbatimText.Amount().Matches(text)
            .Where(match => !match.Value.Any(VerbatimText.IsEastAsianLetter))
            .Select(match => VerbatimText.Normalize(match.Value));
    }

    internal static string NormalizeMetricQuantities(string text) => CommonQuantity().Replace(
        VerbatimText.FoldWidth(text), match => " " + FormatQuantity(match) + " ");

    private static string FormatQuantity(Match match)
    {
        var unit = match.Groups["unit"].Value.ToLowerInvariant();
        var currency = match.Groups["currency"].Value;
        var suffixCurrency = unit switch
        {
            "dollar" or "dollars" => "$",
            "euro" or "euros" => "€",
            "pounds sterling" => "£",
            _ => "",
        };
        var percent = unit == "%" || unit.StartsWith("per", StringComparison.Ordinal);
        if ((currency.Length > 0 && (percent || suffixCurrency.Length > 0 && currency != suffixCurrency))
            || match.Groups["sign"].Success && match.Groups["signAfter"].Success)
        {
            return match.Value;
        }

        var number = match.Groups["number"].Value.Replace(",", "", StringComparison.Ordinal)
            .Replace("\u00A0", "", StringComparison.Ordinal).Replace("\u202F", "", StringComparison.Ordinal);
        var factor = match.Groups["scale"].Value.ToLowerInvariant() switch
        {
            "thousand" => 1_000m,
            "million" => 1_000_000m,
            "billion" => 1_000_000_000m,
            _ => 1m,
        };
        if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
            || amount > decimal.MaxValue / factor)
        {
            return match.Value;
        }

        var sign = match.Groups["sign"].Value + match.Groups["signAfter"].Value;
        var symbol = currency.Length > 0 ? currency : suffixCurrency;
        return sign + symbol + (amount * factor).ToString("0.############################", CultureInfo.InvariantCulture)
            + (percent ? "%" : "");
    }

    private static string OutsideQuotes(string text)
    {
        var chars = text.ToCharArray();
        foreach (var span in AnswerParser.FindQuoteSpans(text))
        {
            Array.Fill(chars, ' ', span.Start, span.End - span.Start + 1);
        }

        return new string(chars);
    }

    private static bool HasOppositeDecision(string prose, SpokenRun[] speech)
    {
        var source = speech.SelectMany(run => Decision().Matches(run.Text)).ToArray();
        foreach (Match claim in Decision().Matches(prose))
        {
            var subject = claim.Groups["subject"].Value;
            var sameSubject = source.Where(decision => SameGroup(decision, claim, "subject")).ToArray();
            if (subject.ToLowerInvariant() is "it" or "they" or "we" or "i" or "not" or "never")
            {
                continue;
            }

            if (sameSubject.Length > 0 && sameSubject.All(decision => OppositeDecision(claim, decision)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool OppositeDecision(Match claim, Match source)
    {
        var claimApproved = claim.Groups["decision"].Value.ToLowerInvariant() is "approved" or "accepted";
        var sourceApproved = source.Groups["decision"].Value.ToLowerInvariant() is "approved" or "accepted";
        var eitherNegated = claim.Groups["not"].Success || source.Groups["not"].Success;
        return eitherNegated
            ? SameGroup(claim, source, "decision") && claim.Groups["not"].Success != source.Groups["not"].Success
            : claimApproved != sourceApproved;
    }

    private static bool HasOppositeClause(string prose, SpokenRun[] speech)
    {
        var source = speech.SelectMany(run => NegatedClause().Matches(run.Text)).ToArray();
        foreach (Match claim in NegatedClause().Matches(prose))
        {
            var sameClause = source.Where(clause => SameGroup(claim, clause, "subject")
                && SameGroup(claim, clause, "verb") && SameGroup(claim, clause, "rest")).ToArray();
            if (sameClause.Length > 0 && sameClause.All(clause => clause.Groups["not"].Success != claim.Groups["not"].Success))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameGroup(Match first, Match second, string group) =>
        string.Equals(first.Groups[group].Value, second.Groups[group].Value, StringComparison.OrdinalIgnoreCase);
}
