using System.Globalization;

namespace Parakeet.Core.Answers;

/// <summary>
/// One citation as the model wrote it: an opaque segment id or run of ids — <c>S12</c>,
/// <c>S12-S15</c> (also <c>S12-15</c>) — or the admitted-uncited marker <c>?</c>. The model never writes a
/// timestamp; the app resolves ids to a <c>TranscriptSegment</c>'s times, and an id that does
/// not resolve renders as unresolved rather than ever becoming a time a reader might trust.
/// </summary>
/// <remarks>
/// Ids are 1-based positions in the transcript's segment array — the file format carries no id
/// field, so the one-based position identifies a segment only in the source transcript.
/// </remarks>
public sealed record Citation
{
    /// <summary>The trimmed text between the brackets, including malformed labels.</summary>
    public required string Raw { get; init; }

    /// <summary>1-based first segment of the cited run, or null when <see cref="Raw"/> did not parse.</summary>
    public int? StartSegment { get; init; }

    /// <summary>1-based last segment, inclusive; equals <see cref="StartSegment"/> for a point citation.</summary>
    public int? EndSegment { get; init; }

    /// <summary>The model admitted it could not anchor the claim: <c>[?]</c>.</summary>
    public bool IsUncitedMarker => Raw == "?";

    /// <summary>Both ids parsed. Whether they resolve against a transcript is the validator's question.</summary>
    public bool IsWellFormed => StartSegment is not null && EndSegment is not null;

    public static Citation Uncited { get; } = new() { Raw = "?" };

    /// <summary>
    /// Parses <c>S12</c>, <c>S12-S15</c> and the unambiguous shorthand <c>S12-15</c>. A backwards
    /// range parses and then fails the validator's ordering check. Syntax failures retain
    /// <see cref="Raw"/> without bounds; successful parses retain it too.
    /// </summary>
    public static Citation Parse(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);

        var text = raw.Trim();
        if (text == "?")
        {
            return Uncited;
        }

        return TryBounds(text, out var first, out var last)
            ? new Citation { Raw = text, StartSegment = first, EndSegment = last }
            : new Citation { Raw = text };
    }

    /// <summary>True when <paramref name="raw"/> is something a citation bracket can hold at all.</summary>
    public static bool LooksLikeCitation(string raw)
    {
        var text = raw.Trim();
        return text == "?" || TryBounds(text, out _, out _);
    }

    // Extract citation-shaped syntax failures as unresolved chips so an en dash or a bad
    // endpoint cannot leave an apparent source ID embedded next to a valid citation.
    internal static bool LooksLikeMalformedCitation(string raw)
    {
        var trimmed = raw.AsSpan().Trim();
        return trimmed.Length >= 2 && trimmed[0] == 'S' && char.IsDigit(trimmed[1]);
    }

    private static bool TryBounds(ReadOnlySpan<char> text, out int first, out int last)
    {
        var dash = text.IndexOf('-');
        if (dash < 0)
        {
            var parsed = TryId(text, out first);
            last = first;
            return parsed;
        }

        last = 0;
        return TryId(text[..dash], out first) && TryRangeEnd(text[(dash + 1)..], out last);
    }

    // A leading S establishes that this is a segment range. The second endpoint may omit it,
    // as real model output does; a bare number is still never admitted as a point citation.
    // NumberStyles.None rejects signs and additional separators rather than guessing at them.
    private static bool TryRangeEnd(ReadOnlySpan<char> text, out int id) =>
        TryId(text, out id)
        || int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id);

    private static bool TryId(ReadOnlySpan<char> text, out int id)
    {
        id = 0;
        var trimmed = text.Trim();
        return trimmed.Length >= 2
            && trimmed[0] == 'S'
            && int.TryParse(trimmed[1..], NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }
}
