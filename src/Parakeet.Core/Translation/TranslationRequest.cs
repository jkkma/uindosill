using Parakeet.Core.Text;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Translation;

/// <summary>
/// Exactly what one segment hands to the model: the source string it reads, and the surrounding
/// text the caller asked to be carried with it.
/// </summary>
/// <remarks>
/// <para>
/// This type exists so that no translator ever builds a source string by hand. The target-language
/// token is mandatory where the checkpoint reads one and its absence is invisible — the
/// many-to-one checkpoint given Spanish without <c>&gt;&gt;eng&lt;&lt;</c> returns fluent German
/// rather than an error — so the marking belongs at the seam, where forgetting it is not an option
/// a translator has, rather than in a comment every implementation is trusted to have read.
/// </para>
/// <para>
/// <b>A checkpoint that reads no token is a declaration, not an omission.</b> The Japanese
/// checkpoint added 2026-09-04 translates one language into one and its vocabulary has no
/// <c>&gt;&gt;eng&lt;&lt;</c>; given the token, it tokenises it as text and translates it. So a
/// translator whose capabilities carry a null token gets bare sources, and only a null says that —
/// a blank is still refused, because blank is the shape a forgotten token takes.
/// </para>
/// </remarks>
public sealed record TranslationRequest
{
    /// <summary>Index into the segment list this came from, so a refusal can name it.</summary>
    public required int SegmentIndex { get; init; }

    /// <summary>
    /// What the model reads. Begins with the translator's target token when it declares one;
    /// built only by <see cref="Build"/>.
    /// </summary>
    public required string Source { get; init; }

    /// <summary>
    /// The text of the preceding segments the caller asked for, oldest first, unmarked — context is
    /// something a decode loop folds in, and only the segment actually being translated carries the
    /// target token. Empty when <see cref="TranslationOptions.ContextSegments"/> is zero, which is
    /// the default.
    /// </summary>
    public required IReadOnlyList<string> Context { get; init; }

    /// <summary>
    /// Builds one request per segment, in order, marking every source with
    /// <paramref name="targetToken"/> — or marking none, when the translator declares it reads no
    /// token by passing null.
    /// </summary>
    public static IReadOnlyList<TranslationRequest> Build(
        IReadOnlyList<TranscriptSegment> segments,
        TranslationOptions options,
        string? targetToken)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(options);
        RequireTokenOrNone(targetToken);
        options.Validate();

        var requests = new List<TranslationRequest>(segments.Count);

        for (var i = 0; i < segments.Count; i++)
        {
            var first = Math.Max(0, i - options.ContextSegments);
            var context = new List<string>(i - first);
            for (var j = first; j < i; j++)
            {
                // Normalised the same way the source is. Context is text the model reads, so a
                // compound number word left in it is the same hazard one segment later.
                var previous = GermanNumberWords.ToDigits(segments[j].Text).Trim();
                if (previous.Length > 0)
                {
                    context.Add(previous);
                }
            }

            requests.Add(new TranslationRequest
            {
                SegmentIndex = i,
                Source = Mark(segments[i].Text, targetToken),
                Context = context,
            });
        }

        return requests;
    }

    /// <summary>
    /// The target token, a space, then the text — with the text's own edges trimmed and its German
    /// compound number words turned into digits.
    /// </summary>
    /// <remarks>
    /// It is unconditional rather than a flag, because it is measured to be a no-op on anything
    /// that is not a German compound: over all 25 FLEURS <c>test</c> configs — 20,146 rows, 8,499
    /// distinct sentences, every language the catalogue claims — it changed nothing. That check is
    /// <c>GermanNumberWordsTests.ItChangesNothingInFleursWrittenText</c> and it is re-runnable, so
    /// the claim that the shipping path still sends the translator the sentences the published
    /// chrF++ figures describe is a test rather than a memory.
    /// </remarks>
    public static string Mark(string text, string? targetToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        RequireTokenOrNone(targetToken);

        var normalised = GermanNumberWords.ToDigits(text).Trim();
        return targetToken is null ? normalised : $"{targetToken} {normalised}";
    }

    /// <summary>
    /// True when <paramref name="source"/> carries <paramref name="targetToken"/> — or when there
    /// is no token to carry.
    /// </summary>
    public static bool IsMarked(string source, string? targetToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        RequireTokenOrNone(targetToken);

        return targetToken is null || source.StartsWith(targetToken, StringComparison.Ordinal);
    }

    private static void RequireTokenOrNone(string? targetToken)
    {
        if (targetToken is not null && string.IsNullOrWhiteSpace(targetToken))
        {
            throw new ArgumentException(
                "A blank target token is a forgotten one, not a declaration that the checkpoint reads none: " +
                "pass null for a single-direction checkpoint.",
                nameof(targetToken));
        }
    }
}
