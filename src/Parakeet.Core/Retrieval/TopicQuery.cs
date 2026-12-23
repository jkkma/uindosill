using Parakeet.Core.Answers;

namespace Parakeet.Core.Retrieval;

/// <summary>Question-specific lexical analysis. Citation matching and the raw BM25 baseline
/// deliberately do not use these expansions or stop words.</summary>
internal sealed record TopicQuery(string[] Terms, string? Subject, IReadOnlyList<string> Tokens)
{
    internal static readonly string[] DecisionTerms = ["decide", "decides", "decided", "deciding", "decision", "decisions"];

    private static readonly HashSet<string> QuestionWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "about", "of", "on", "in", "at", "to", "for", "and", "or", "with", "by", "from",
        "what", "which", "who", "whom", "when", "where", "why", "how",
        "do", "does", "did", "is", "are", "was", "were", "be", "been",
        "have", "has", "had", "can", "could", "would", "should", "will", "shall", "might",
        "i", "me", "my", "you", "your", "we", "our", "they", "their", "them",
        "he", "his", "him", "she", "her", "it", "its", "this", "that", "these", "those",
        "say", "says", "said", "saying", "talk", "talks", "talked", "talking",
        "discuss", "discusses", "discussed", "discussing", "mention", "mentioned",
        "think", "thinks", "thought", "thinking", "feel", "felt", "tell", "tells", "told",
        "explain", "explained", "please", "video", "recording", "transcript", "host", "hosts", "speaker", "speakers",
        "also", "else", "more", "summarize", "summarise", "summary", "recap", "happened", "much",
        "s", "t", "ve", "re", "ll", "d", "m",
    };

    private static readonly HashSet<string> DecisionQuestionWords = new(StringComparer.Ordinal)
    {
        "make", "makes", "made", "making", "reach", "reaches", "reached", "reaching",
        "finally", "ultimately", "eventually", "actually", "really", "regarding", "concerning",
    };

    // Activate each list only with a matching question cue. For example, German articles
    // should not discard the English content word "die". This is not language detection.
    private static readonly (string[] Cues, string[] Scaffolding)[] QuestionForms =
    [
        (["qué", "cuál", "cuándo", "quién", "dijo", "dijeron"],
            ["el", "la", "los", "las", "de", "del", "se", "sobre", "acerca", "en", "es", "fue", "que", "habló", "hablaron", "orador", "hablante", "ponente"]),
        (["qu", "que", "quel", "quelle", "quand", "qui", "parlé"],
            ["ce", "est", "qui", "le", "la", "les", "de", "du", "des", "l", "il", "elle", "sur", "dit", "ont", "été", "au", "sujet", "locuteur", "intervenant"]),
        (["wer", "wie", "wann", "wurde", "über", "gesagt"],
            ["der", "die", "das", "dem", "den", "des", "zu", "zum", "zur", "von", "ist", "hat", "haben", "sie", "sprecher", "gesprochen"]),
        (["qual", "quando", "disse", "disseram", "falou"],
            ["o", "os", "as", "que", "é", "foi", "do", "da", "sobre", "orador", "falante"]),
        (["cosa", "quale", "detto", "parlato"],
            ["che", "il", "la", "di", "del", "della", "sul", "sulla", "ha", "hanno", "riguardo", "relatore"]),
        (["wat", "wie", "wanneer", "zei", "zeiden"], ["hij", "zij", "de", "het", "een", "over", "spreker"]),
        (["τι", "πότε", "ποιος", "είπε", "είπαν"], ["για", "σχετικά", "με", "ο", "η", "το", "τον", "την", "της", "του", "ομιλητής"]),
        (["co", "kto", "kiedy", "powiedział", "powiedziała", "powiedzieli"], ["o", "na", "temat", "mówca", "tym", "się"]),
        (["gì", "nói", "nào"], ["người", "phát", "biểu", "về", "đã", "là", "họ", "anh", "ấy", "cô"]),
        (["что", "кто", "когда", "сказали", "сказал"], ["о", "об", "на", "про", "они", "спикер", "говорили"]),
    ];

    // Remove phrase scaffolding before making overlapping pairs. Otherwise e.g. the pair
    // "です" in a question about an absent topic can anchor any polite Japanese reply.
    private static readonly string[] EastAsianPhrases =
    [
        "について", "に関して", "何と言いましたか", "何を言いましたか", "何と話しましたか", "と言っていましたか",
        "話していましたか", "話しましたか", "言いましたか", "何ですか", "いつですか", "どこですか", "ですか", "ましたか", "ますか", "話者", "発言者",
        "说了些什么", "說了些什麼", "说了什么", "說了什麼", "谈到了什么", "說什麼", "为什么", "為什麼", "什么", "什麼",
        "他们", "他們", "关于", "關於", "提到", "发言人", "發言人", "演讲者", "說話者", "说话者", "讨论", "討論",
        "무엇이라고", "말했나요", "말했습니까", "대해서", "대해", "화자는",
    ];

    public static TopicQuery Parse(string question, bool hasReferences)
    {
        var subject = QuestionRouter.RequestedSpeaker(question);
        var names = SearchTokenizer.Tokenize(subject ?? "");
        foreach (var phrase in EastAsianPhrases)
        {
            question = question.Replace(phrase, " ", StringComparison.Ordinal);
        }

        var tokens = SearchTokenizer.QueryTerms(question);
        var forms = QuestionForms.Where(form => form.Cues.Intersect(tokens).Any()).ToArray();
        var decision = tokens.Any(term => DecisionTerms.Contains(term));
        var issue = tokens.Any(term => term.TrimEnd('s') is "problem" or "issue" or "risk" or "challenge" or "concern" or "obstacle");
        var words = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var term = tokens[i];
            if ((!names.Contains(term) && QuestionWords.Contains(term))
                || forms.Any(form => form.Cues.Contains(term) || form.Scaffolding.Contains(term))
                || (term == "speaker" && i + 1 < tokens.Count && tokens[i + 1].All(char.IsDigit))
                || (i > 0 && tokens[i - 1] == "speaker" && term.All(char.IsDigit))
                || term is "は" or "の" or "が" or "を" or "に" or "と" or "か" or "何" or "的" or "了" or "对" or "是" or "吗")
            {
                continue;
            }

            if (issue && term is "came" or "come" && i + 1 < tokens.Count && tokens[i + 1] == "up")
            {
                i++;
                continue;
            }

            // "what did they decide to make" has an action. "what decision did they make" does not.
            if (decision && DecisionQuestionWords.Contains(term)
                && !(i >= 2 && tokens[i - 1] == "to" && DecisionTerms.Contains(tokens[i - 2])))
            {
                continue;
            }

            words.Add(DecisionTerms.Contains(term) ? "decision" : term);
        }

        if (words.Count == 0 && !hasReferences && tokens.Count == 1)
        {
            words.Add(tokens[0]); // Literal searches such as "they" or "Why?".
        }

        return new TopicQuery(words.Distinct(StringComparer.Ordinal).ToArray(), subject, tokens);
    }
}
