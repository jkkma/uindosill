using Parakeet.Core.Retrieval;

namespace Parakeet.Core.Answers;

/// <summary>Why the router sent a question the way it did — the reason, not a score.</summary>
public enum RoutingBasis
{
    /// <summary>The question asks for the recording as a whole in so many words.</summary>
    GlobalCue = 0,

    /// <summary>Every term in it is one the index cannot order windows by.</summary>
    NothingToRankOn = 1,

    /// <summary>The question names something the index can find.</summary>
    Findable = 2,

    /// <summary>Global by kind, read in bounded sections because it does not fit the ordinary context.</summary>
    GlobalButTooLong = 3,
}

/// <summary>How the direct subject of a follow-up refers to the prior speaker.</summary>
public enum FollowUpSpeakerReference
{
    None,
    SameSpeaker,
    RelatedPerson,
    PreviousSpeakers,
}

/// <summary>One routing call's outcome: the mode, why, and the sentence a reader is owed when
/// the mode is not what the question asked for.</summary>
public sealed record RoutingDecision
{
    public required AnswerMode Mode { get; init; }

    public required RoutingBasis Basis { get; init; }

    /// <summary>Explains the extra section-reading pass for a long recording. Otherwise null.</summary>
    public string? Notice { get; init; }
}

/// <summary>
/// Picks retrieval or the whole transcript from the question itself, so a person does not have to
/// know which tier answers which shape of question. The register's decision 3 sketched exactly
/// this — "a heuristic first … and the model itself as the classifier if the heuristic fails" —
/// and what is built here is the heuristic half.
/// </summary>
/// <remarks>
/// <para>
/// <b>The model is not the classifier, and cannot be here.</b> Routing decides the context the
/// child process is started with, so a model-based classifier would have to load a model in order
/// to decide how to load it. Routing therefore stays lexical and runs before anything is loaded —
/// the same reason retrieval runs before the transcriber is unloaded.
/// </para>
/// <para>
/// <b>It leans to retrieval when unsure, because the two mistakes do not cost the same.</b>
/// Answering a pointed question from the whole recording costs a prefill measured in minutes on
/// integrated graphics; answering a global question from retrieval costs seconds and a visibly
/// thin answer the asker can immediately re-ask. Cheap-and-obviously-wrong beats
/// expensive-and-plausible, which is the same reasoning the register applies to the global path
/// degrading into "the model saw a tenth of the transcript and guessed the rest".
/// </para>
/// <para>
/// <b>Nothing here is measured.</b> The labelled question set's `global` questions are what
/// will say how often either rule is right. `docs/UNPROVEN.md` carries that. The second rule does not depend on a
/// vocabulary at all, and it is deliberately the fallback rather than the primary: it fires only
/// when every term is ubiquitous, which most global questions are not, because they use words
/// like "summary" that the recording itself never says.
/// </para>
/// </remarks>
public static class QuestionRouter
{
    /// <summary>
    /// Word beginnings that ask for the whole recording. Stems rather than words so one entry
    /// covers "summary", "summarise", "summarized" and the rest without a list per inflection.
    /// </summary>
    private static readonly string[] GlobalStems =
    [
        "summar", "recap", "overview", "synopsis", "gist", "rundown", "tldr", "takeaway",
    ];

    /// <summary>
    /// Whole phrases, matched on word boundaries against the normalised question. Written in the
    /// tokenizer's own normal form — punctuation is gone, so "tl;dr" is "tl dr" and "what's" is
    /// "what s".
    /// </summary>
    private static readonly string[] GlobalPhrases =
    [
        "main topic", "main topics", "main point", "main points",
        "key point", "key points", "key takeaway", "key takeaways",
        "big picture", "high level", "tl dr", "overall", "in general",
        "what is this about", "what s this about", "what was this about",
        "what is this recording about", "what is it about",
        "what topics", "which topics", "what happened in this",
    ];

    private static readonly string[] DiscussionPhrases =
    [
        "what do they talk about", "what did they talk about", "what are they talking about",
        "what do they discuss", "what did they discuss", "what is discussed", "what was discussed",
    ];

    // Common summary requests in languages that use words. Keep standalone cue words for
    // unambiguous nouns and use request phrases for forms that have another common meaning.
    private static readonly string[] SummaryPhrases =
    [
        "dame un resumen", "haz un resumen", "un resumen", "resume la grabación", "resume el audio",
        "resume el vídeo", "resume el video", "resume la reunión", "resúmeme",
        "faça um resumo", "resuma", "résume", "fais un résumé", "un résumé",
        "zusammenfassung", "fass zusammen", "fasse zusammen", "riassumi", "riassunto",
        "краткое содержание", "подведи итоги", "ملخص", "لخص", "özetle",
        "samenvatting", "vat samen", "vat het samen",
        "περίληψη", "κάνε μια περίληψη", "συνόψισε",
        "podsumowanie", "podsumuj", "streść",
        "tóm tắt", "tổng quan",
    ];

    private static readonly IReadOnlyList<string> EastAsianSummaryTerms =
        new[] { "要約", "まとめて", "概要", "摘要", "概述", "总结", "總結", "요약" }
        .Select(SearchTokenizer.Normalize).ToArray();

    private static readonly string[] FollowUpPhrases =
    [
        "what else", "anything else", "who else", "tell me more", "say more", "what happened next", "how so",
        "what about that", "what did they mean", "say why", "why is that", "does that mean",
        "vertel meer", "hoezo", "πες περισσότερα", "πες μου περισσότερα",
        "powiedz więcej", "dlaczego tak", "nói thêm", "giải thích thêm",
    ];

    private static readonly string[] FurtherSpeakerRemarks =
    [
        "wat zei hij nog meer", "wat zei zij nog meer", "wat zei hij verder", "wat zei zij verder",
        "τι άλλο είπε", "τι είπε στη συνέχεια",
        "co jeszcze powiedział", "co jeszcze powiedziała",
        "anh ấy còn nói gì", "cô ấy còn nói gì",
    ];

    private static readonly string[] ScopedFollowUpSummaries =
    [
        "vat samen wat hij zei", "vat samen wat zij zei",
        "συνόψισε τι είπε", "σύνοψισε τι είπε",
        "podsumuj co powiedział", "podsumuj co powiedziała",
        "tóm tắt những gì anh ấy nói", "tóm tắt những gì cô ấy nói",
    ];

    private static readonly string[] ActionItemRequests =
    [
        "what are the next steps", "what are our next steps", "what should we do next", "list the action items", "what are the action items",
        "wat zijn de volgende stappen", "ποια είναι τα επόμενα βήματα", "jakie są następne kroki",
        "các bước tiếp theo là gì",
    ];

    private static readonly HashSet<string> UnscopedSummaryWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "for", "me", "this", "that", "it", "them", "all",
        "briefly", "brief", "quickly", "quick", "please", "main", "key", "major", "important",
        "full", "entire", "whole", "complete", "general", "overview", "summary",
        "recording", "transcript", "meeting", "video", "audio", "discussion", "conversation",
        "topics", "points", "takeaways", "decisions", "events", "highlights", "themes", "moments",
        "covered", "discussed", "mentioned", "described",
    };

    /// <summary>Recognizes questions whose subject is likely in the previous exchange.</summary>
    public static bool NeedsConversationContext(string question)
    {
        var tokens = SearchTokenizer.Tokenize(question);
        if (tokens.Count == 0 || AsksForTheWholeRecording(question)
            || tokens.Contains("recording") || tokens.Contains("transcript")
            || tokens.Contains("whole") || tokens.Contains("entire"))
        {
            return false;
        }

        if (tokens.Any(token => token is "he" or "she" or "him" or "her" or "his" or "hij" or "zij" or "hem"
            or "αυτός" or "αυτή" or "ona")
            || IsKnownSpeakerContinuation(tokens)
            || (SpeechSubject(tokens) is { Subject: var related } && IsPossessiveSubject(related)))
        {
            return true;
        }

        if (NamesFollowUpTopic(tokens))
        {
            return false;
        }

        if (tokens[0] is "and" or "elaborate" || HasContextDependentScope(tokens) || AsksForMoreFromSpeaker(question)
            || (tokens.Count == 1 && tokens[0] is "why" or "when" or "where" or "how"))
        {
            return true;
        }

        var normalized = " " + string.Join(' ', tokens) + " ";
        return FollowUpPhrases.Any(phrase => normalized.Contains(" " + phrase + " ", StringComparison.Ordinal))
            || (tokens.Count <= 5 && tokens[^1] is "it" or "that");
    }

    /// <summary>Checks for a named topic in an "about", "regarding", or "concerning" phrase.</summary>
    public static bool NamesFollowUpTopic(string question) => NamesFollowUpTopic(SearchTokenizer.Tokenize(question));

    /// <summary>Recognizes a follow-up that asks for a person's identity.</summary>
    public static bool AsksWho(string question) => WhoSubjectLength(SearchTokenizer.Tokenize(question)) > 0;

    /// <summary>Distinguishes questions about an actor from questions about who spoke.</summary>
    public static bool AsksWhoActed(string question) =>
        ActorPredicate(SearchTokenizer.Tokenize(question)) is { Length: > 0 };

    public static bool AsksWhoSpoke(string question)
    {
        var tokens = SearchTokenizer.Tokenize(question);
        return WhoSubjectLength(tokens) > 0 && ActorPredicate(tokens) is null;
    }

    internal static string? ActorPredicate(IReadOnlyList<string> tokens)
    {
        var start = WhoSubjectLength(tokens);
        if (start == 0)
        {
            return null;
        }

        var predicate = start < tokens.Count ? tokens[start] : "";
        if (predicate is "is" or "are" or "was" or "were" or "did" or "do" or "does"
            or "will" or "would" or "can" or "could" or "has" or "have" or "had")
        {
            return "";
        }

        return predicate is "say" or "says" or "said" or "speak" or "speaks" or "spoke"
            or "mention" or "mentions" or "mentioned" or "announce" or "announces" or "announced"
            or "report" or "reports" or "reported" or "tell" or "tells" or "told"
            or "ask" or "asks" or "asked" or "state" or "states" or "stated"
            or "confirm" or "confirms" or "confirmed" or "explain" or "explains" or "explained"
            or "describe" or "describes" or "described" or "write" or "writes" or "wrote"
            or "reply" or "replies" or "replied" or "recall" or "recalls" or "recalled"
            ? null : predicate;
    }

    private static int WhoSubjectLength(IReadOnlyList<string> tokens)
    {
        var start = tokens.Count > 0 && tokens[0] == "and" ? 1 : 0;
        if (tokens.Count > start && tokens[start] is "who" or "whom")
        {
            return start + 1;
        }

        return tokens.Count > start + 1 && tokens[start] == "which" && tokens[start + 1] is "person" or "speaker"
            ? start + 2 : 0;
    }

    /// <summary>Finds the direct subject of an English question such as "What did Maria say?".</summary>
    public static string? RequestedSpeaker(string question)
    {
        var tokens = SearchTokenizer.Tokenize(question);
        var subject = SpeechSubject(tokens)?.Subject ?? ScopedSummarySubject(tokens);
        if (subject is null
            || subject is "i" or "you" or "he" or "she" or "it" or "we" or "they" or "the speaker" or "the speakers"
            || IsPossessiveSubject(subject))
        {
            return null;
        }

        return subject;
    }

    /// <summary>Distinguishes a direct pronoun from a new subject such as "her manager".</summary>
    public static FollowUpSpeakerReference SpeakerReference(string question)
    {
        var tokens = SearchTokenizer.Tokenize(question);
        var speech = SpeechSubject(tokens);
        var subject = speech?.Subject ?? ScopedSummarySubject(tokens);
        if (subject is "he" or "she" || IsKnownSpeakerContinuation(tokens))
        {
            return FollowUpSpeakerReference.SameSpeaker;
        }

        if (speech is { Subject: "they", AsksForMore: true })
        {
            return FollowUpSpeakerReference.PreviousSpeakers;
        }

        return subject is not null && IsPossessiveSubject(subject)
            ? FollowUpSpeakerReference.RelatedPerson : FollowUpSpeakerReference.None;
    }

    private static (string Subject, bool AsksForMore)? SpeechSubject(IReadOnlyList<string> tokens)
    {
        var index = tokens.Count > 0 && tokens[0] == "and" ? 1 : 0;
        var asksForRemarks = index < tokens.Count && tokens[index] is "what" or "did" or "do" or "does";
        var more = false;
        if (index < tokens.Count && tokens[index] is "what" or "who" or "when" or "where" or "why" or "how")
        {
            index++;
            if (index < tokens.Count && tokens[index] is "else" or "more" or "exactly")
            {
                more = tokens[index] is "else" or "more";
                index++;
            }
        }

        if (index >= tokens.Count || tokens[index] is not ("did" or "do" or "does"))
        {
            return null;
        }

        var subjectStart = index + 1;
        for (var verb = subjectStart + 1; verb < tokens.Count; verb++)
        {
            if (tokens[verb] is not ("say" or "mention" or "tell" or "think" or "add" or "explain" or "react" or "respond"
                or "announce" or "present" or "reject" or "support"))
            {
                continue;
            }

            // Names and possessive phrases can be several words. Stop before an
            // intervening construction such as "try to say" and trim its modifiers.
            var subjectEnd = verb;
            for (var i = subjectStart + 1; i + 1 < verb; i++)
            {
                if (tokens[i + 1] == "to" && tokens[i] is "attempt" or "choose" or "decide" or "expect"
                    or "forget" or "have" or "hope" or "intend" or "like" or "manage" or "mean" or "need"
                    or "plan" or "prefer" or "refuse" or "remember" or "seem" or "try" or "use" or "want" or "wish")
                {
                    subjectEnd = i;
                    break;
                }
            }

            while (subjectEnd > subjectStart + 1
                && tokens[subjectEnd - 1] is "not" or "also" or "actually" or "really" or "exactly" or "even"
                    or "ever" or "previously" or "specifically" or "just")
            {
                more |= tokens[--subjectEnd] == "also";
            }

            var subject = IsSubjectPronoun(tokens[subjectStart]) ? tokens[subjectStart]
                : string.Join(' ', tokens.Skip(subjectStart).Take(subjectEnd - subjectStart));
            more |= tokens[verb] == "add"
                || verb + 1 < tokens.Count && tokens[verb + 1] is "more" or "else" or "also"
                || verb + 2 < tokens.Count && tokens[verb + 1] == "anything" && tokens[verb + 2] == "else";
            return (subject, asksForRemarks && more);
        }

        return null;
    }

    private static bool IsSubjectPronoun(string token) => token is "i" or "you" or "he" or "she" or "it" or "we" or "they";

    private static bool IsPossessiveSubject(string subject)
    {
        var end = subject.IndexOf(' ');
        return end > 0 && subject[..end] is "her" or "his" or "their" or "my" or "your" or "our" or "its";
    }

    /// <summary>Whether a follow-up asks for further remarks by the referenced voice or voices.</summary>
    public static bool AsksForMoreFromSpeaker(string question)
    {
        var tokens = SearchTokenizer.Tokenize(question);
        return !NamesFollowUpTopic(tokens)
            && (SpeechSubject(tokens) is { Subject: "he" or "she" or "they", AsksForMore: true }
                || ScopedSummarySubject(tokens) is "he" or "she"
                || IsKnownSpeakerContinuation(tokens));
    }

    /// <summary>Recognizes a recording-wide request for assigned actions and follow-up commitments.</summary>
    public static bool AsksForActionItems(string question) =>
        ActionItemRequests.Contains(WithoutLeadingAnd(SearchTokenizer.Normalize(question)), StringComparer.Ordinal);

    /// <summary>Recognizes the recording-wide decision question offered by the Ask tab.</summary>
    public static bool AsksAboutDecisions(string question) => IsDecisionQuestion(WithoutLeadingAnd(SearchTokenizer.Normalize(question)));

    private static bool IsDecisionQuestion(string normalized) =>
        normalized is "what did they decide" or "what was decided" or "what were the decisions";

    private static string WithoutLeadingAnd(string normalized) => normalized.StartsWith("and ", StringComparison.Ordinal)
        ? normalized[4..] : normalized;

    private static bool NamesFollowUpTopic(IReadOnlyList<string> tokens)
    {
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            if (tokens[i] is "about" or "regarding" or "concerning"
                && tokens.Skip(i + 1).Any(token => token is not ("a" or "an" or "the" or "that" or "this"
                    or "it" or "them" or "those" or "these" or "other" or "one" or "ones")))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Routes one question.
    /// </summary>
    /// <param name="question">What the person typed.</param>
    /// <param name="retriever">The index over this transcript — the second rule's evidence.</param>
    /// <param name="wholeTranscriptIsAffordable">
    /// Whether the whole recording fits the ordinary answer context in one pass. When it does
    /// not, the app reads bounded sections and combines their notes; that takes more requests
    /// and can take longer, but it does not allocate one large context or sample away speech.
    /// </param>
    public static RoutingDecision Route(
        string question, Bm25Retriever retriever, bool wholeTranscriptIsAffordable)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(retriever);

        return Route(question, retriever.EveryTermIsUbiquitous, () => wholeTranscriptIsAffordable);
    }

    /// <summary>Reads the vocabulary and sizes the whole transcript only when the routing decision needs them.</summary>
    public static RoutingDecision Route(
        string question, Func<string, bool> everyTermIsUbiquitous, Func<bool> wholeTranscriptIsAffordable)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(everyTermIsUbiquitous);
        ArgumentNullException.ThrowIfNull(wholeTranscriptIsAffordable);

        var basis =
            AsksForTheWholeRecording(question) ? RoutingBasis.GlobalCue
            : everyTermIsUbiquitous(question) ? RoutingBasis.NothingToRankOn
            : RoutingBasis.Findable;

        if (basis == RoutingBasis.Findable)
        {
            return new RoutingDecision { Mode = AnswerMode.Retrieval, Basis = basis };
        }

        if (!wholeTranscriptIsAffordable())
        {
            return new RoutingDecision
            {
                // The app reads all sections and combines their cited notes. The bounded
                // context controls memory without leaving holes between sampled passages.
                Mode = AnswerMode.MapReduce,
                Basis = RoutingBasis.GlobalButTooLong,

                // The extra reading stage should explain why the final answer has not started.
                Notice = "This recording is long, so I’m reading it in sections before combining the summary.",
            };
        }

        return new RoutingDecision { Mode = AnswerMode.WholeTranscript, Basis = basis };
    }

    /// <summary>
    /// Whether the question names the recording as a whole. Normalised through the same tokenizer
    /// retrieval uses, so accents, case and punctuation are handled once and identically.
    /// </summary>
    public static bool AsksForTheWholeRecording(string question)
    {
        ArgumentNullException.ThrowIfNull(question);

        var tokens = SearchTokenizer.Tokenize(question);
        var normalised = WithoutLeadingAnd(string.Join(' ', tokens));
        if (normalised.Length == 0)
        {
            return false;
        }

        var padded = " " + normalised + " ";
        if (HasContextDependentScope(tokens) || IsScopedSummary(tokens))
        {
            return false;
        }

        if (IsDecisionQuestion(normalised)
            || ActionItemRequests.Contains(normalised, StringComparer.Ordinal)
            || EastAsianSummaryTerms.Any(ContainsPhrase)
            || SummaryPhrases.Any(ContainsPhrase))
        {
            return true;
        }

        if (DiscussionPhrases.Any(ContainsPhrase) && !NamesFollowUpTopic(tokens)
            && tokens[^1] is not ("that" or "it" or "this" or "them"))
        {
            return true;
        }

        return GlobalPhrases.Any(ContainsPhrase)
            || tokens.Any(token => GlobalStems.Any(stem => token.StartsWith(stem, StringComparison.Ordinal)));

        bool ContainsPhrase(string phrase) => padded.Contains(" " + phrase + " ", StringComparison.Ordinal);
    }

    private static bool IsScopedSummary(IReadOnlyList<string> tokens) =>
        ScopedSummarySubject(tokens) is not null
        || ScopedFollowUpSummaries.Contains(string.Join(' ', tokens), StringComparer.Ordinal)
        || (ContainsSummaryStem(tokens) && HasSummaryTopic(tokens));

    private static bool HasSummaryTopic(IReadOnlyList<string> tokens)
    {
        // A trailing recording reference describes where to read, so it cannot introduce
        // a topic. A topic before it still limits the answer to the requested subject.
        var end = SummaryTopicEnd(tokens);
        for (var i = 1; i + 1 < end; i++)
        {
            if (tokens[i] is "about" or "regarding" or "concerning")
            {
                return tokens.Skip(i + 1).Take(end - i - 1).Any(token => !UnscopedSummaryWords.Contains(token));
            }
        }

        var first = 0;
        while (first < end && tokens[first] is "and" or "please" or "briefly" or "quickly")
        {
            first++;
        }

        return end > first + 1 && tokens[first].StartsWith("summar", StringComparison.Ordinal)
            && tokens[first + 1] != "what"
            && tokens.Skip(first + 1).Take(end - first - 1).Any(token => !UnscopedSummaryWords.Contains(token));
    }

    private static int SummaryTopicEnd(IReadOnlyList<string> tokens)
    {
        if (tokens[^1] is not ("recording" or "transcript" or "meeting" or "video" or "audio" or "discussion" or "conversation"))
        {
            return tokens.Count;
        }

        var start = tokens.Count - 2;
        while (start > 0 && tokens[start] is "a" or "the" or "this" or "that" or "all" or "whole" or "full" or "entire" or "complete")
        {
            start--;
        }

        return start > 0 && tokens[start] is "across" or "throughout" or "through" or "over" or "in" or "from" or "during"
            ? start
            : tokens.Count;
    }

    private static bool IsKnownSpeakerContinuation(IReadOnlyList<string> tokens)
    {
        var normalized = WithoutLeadingAnd(string.Join(' ', tokens));
        return FurtherSpeakerRemarks.Contains(normalized, StringComparer.Ordinal)
            || ScopedFollowUpSummaries.Contains(normalized, StringComparer.Ordinal);
    }

    private static bool ContainsSummaryStem(IReadOnlyList<string> tokens) =>
        tokens.Any(token => GlobalStems.Any(stem => token.StartsWith(stem, StringComparison.Ordinal)));

    private static string? ScopedSummarySubject(IReadOnlyList<string> tokens)
    {
        if (!ContainsSummaryStem(tokens))
        {
            return null;
        }

        if (tokens.Count > 2 && tokens[0].StartsWith("summar", StringComparison.Ordinal)
            && tokens[1] is "his" or "her")
        {
            return tokens[1] == "his" ? "he" : "she";
        }

        for (var start = 1; start + 2 < tokens.Count; start++)
        {
            if (tokens[start] != "what")
            {
                continue;
            }

            for (var end = start + 2; end < tokens.Count; end++)
            {
                if (tokens[end] is "said" or "mentioned" or "explained" or "thought" or "added" or "talked" or "discussed")
                {
                    var subject = string.Join(' ', tokens.Skip(start + 1).Take(end - start - 1));
                    return subject is "they" or "everyone" or "everybody" or "people" or "the speakers" or "the hosts"
                        or "was" or "were" or "is" or "are" or "had been" or "has been" or "have been"
                        ? null : subject;
                }
            }
        }

        return null;
    }

    private static bool HasContextDependentScope(IReadOnlyList<string> tokens) => tokens.Count >= 2
        && tokens[^1] is "that" or "it" or "them"
        && (tokens[^2] is "about" or "of" or "on" || tokens.Count == 2 && ContainsSummaryStem(tokens));
}
