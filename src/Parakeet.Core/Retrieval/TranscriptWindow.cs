using Parakeet.Core.Transcription;
using Parakeet.Core.Answers;

namespace Parakeet.Core.Retrieval;

/// <summary>
/// The unit retrieval works in: a contiguous run of segments about a minute long. Segments here
/// average about 27 tokens — too small to be a hit on their own — so the index is built over
/// windows, and a retrieved window <em>is</em> the citation: it carries the segment ids the
/// language model is allowed to cite, which is what makes a retrieved answer citable by
/// construction.
/// </summary>
public sealed record TranscriptWindow
{
    /// <summary>1-based position of the first segment in the run — the <c>S&lt;n&gt;</c> id space.</summary>
    public required int FirstSegment { get; init; }

    /// <summary>1-based position of the last segment in the run, inclusive.</summary>
    public required int LastSegment { get; init; }

    /// <summary>The first segment's start.</summary>
    public required TimeSpan Start { get; init; }

    /// <summary>The last segment's end.</summary>
    public required TimeSpan End { get; init; }

    /// <summary>The run's non-empty segment texts, trimmed, one space between them.</summary>
    public required string Text { get; init; }

    // Keep prompt/citation text exactly as rendered. Synthetic diarisation labels carry
    // neither spoken words nor meaningful numbers, unlike a name supplied by the user.
    internal string? TextWithoutGenericLabels { get; init; }
    internal string SearchText => TextWithoutGenericLabels ?? Text;
    internal string? NumberedSpeakers { get; init; }

    /// <summary>The run as the citation grammar spells it: <c>S12</c> or <c>S12-S20</c>.</summary>
    public string CitationId => FirstSegment == LastSegment
        ? FormattableString.Invariant($"S{FirstSegment}")
        : FormattableString.Invariant($"S{FirstSegment}-S{LastSegment}");

    public TimeSpan Duration => End - Start;

    /// <summary>
    /// The text cut to at most <paramref name="maxLength"/> chars with an ellipsis — never
    /// through a surrogate pair, because a preview ending in U+FFFD reads as corruption. The one
    /// truncation the CLI listing and the Sources expander share.
    /// </summary>
    public string Preview(int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 2);
        if (Text.Length <= maxLength)
        {
            return Text;
        }

        var cut = maxLength - 1;
        if (char.IsHighSurrogate(Text[cut - 1]))
        {
            cut--;
        }

        return Text[..cut] + "…";
    }
}

/// <summary>How the transcript is cut into windows: about a minute at half overlap by default.</summary>
public sealed record TranscriptWindowOptions
{
    /// <summary>~60 s windows at 50 % overlap — the register's decision 3 shape.</summary>
    public static TranscriptWindowOptions Default { get; } = new();

    /// <summary>The 120 s variant decision 3 names for comparison runs.</summary>
    public static TranscriptWindowOptions Wide { get; } = new()
    {
        WindowLength = TimeSpan.FromSeconds(120),
        Stride = TimeSpan.FromSeconds(60),
    };

    /// <summary>
    /// Non-overlapping ~60 s windows tiling the recording end to end — the whole-transcript
    /// path's evidence shape. No overlap on purpose: retrieval's half-overlap exists so a hit
    /// near a window edge finds its context in the neighbour, but a prompt that carries every
    /// window carries every neighbour too, and the overlap would send the transcript twice.
    /// </summary>
    public static TranscriptWindowOptions Cover { get; } = new()
    {
        WindowLength = TimeSpan.FromSeconds(60),
        Stride = TimeSpan.FromSeconds(60),
    };

    public TimeSpan WindowLength { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Distance between window starts; half the length gives 50 % overlap.</summary>
    public TimeSpan Stride { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Cuts a transcript into overlapping windows of contiguous segments.</summary>
public static class TranscriptWindowBuilder
{
    public static IReadOnlyList<TranscriptWindow> Build(
        TranscriptDocument document, TranscriptWindowOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        options ??= TranscriptWindowOptions.Default;
        if (options.WindowLength <= TimeSpan.Zero)
        {
            throw new ArgumentException("Window length must be positive.", nameof(options));
        }

        if (options.Stride <= TimeSpan.Zero || options.Stride > options.WindowLength)
        {
            throw new ArgumentException("Stride must be positive and no longer than the window.", nameof(options));
        }

        // A segment belongs to every window whose time span holds its midpoint, so at half
        // overlap each one appears in two windows and a question landing near a window edge
        // still finds its context whole in the neighbour.
        var midpoints = new List<(int Id, TimeSpan Midpoint)>();
        var last = TimeSpan.Zero;
        var inTimeOrder = true;
        for (var i = 0; i < document.Segments.Count; i++)
        {
            var segment = document.Segments[i];
            if (!segment.IsEmpty)
            {
                var midpoint = segment.Start + ((segment.End - segment.Start) / 2);
                inTimeOrder &= midpoints.Count == 0 || midpoint >= midpoints[^1].Midpoint;
                last = midpoint > last ? midpoint : last;
                midpoints.Add((i + 1, midpoint));
            }
        }

        if (midpoints.Count == 0)
        {
            return [];
        }

        var windows = new List<TranscriptWindow>();
        var seen = new HashSet<(int First, int Last)>();

        if (inTimeOrder)
        {
            // Each grid position holds one contiguous run in transcript order. Advance its
            // two midpoint boundaries together with the grid instead of scanning all segments
            // for each position. Empty segments between the endpoints remain part of the run.
            var first = 0;
            var end = 0;
            for (var k = 0; ; k++)
            {
                var windowStart = k * options.Stride;
                if (windowStart > last)
                {
                    break;
                }

                var windowEnd = windowStart + options.WindowLength;
                while (first < midpoints.Count && midpoints[first].Midpoint < windowStart)
                {
                    first++;
                }

                end = Math.Max(end, first);
                while (end < midpoints.Count && midpoints[end].Midpoint < windowEnd)
                {
                    end++;
                }

                if (first < end)
                {
                    AddRun(midpoints[first].Id, midpoints[end - 1].Id);
                }
            }

            return windows;
        }

        // For a hand-edited transcript, scan the grid through the furthest midpoint and
        // preserve the original order of segment ids within each position. Bridge only gaps
        // containing empty segments, since other speech may belong to another window.
        var previousNonEmpty = new int[document.Segments.Count + 1];
        var lastSeen = 0;
        for (var id = 1; id <= document.Segments.Count; id++)
        {
            previousNonEmpty[id] = lastSeen;
            if (!document.Segments[id - 1].IsEmpty)
            {
                lastSeen = id;
            }
        }

        var ids = new List<int>();
        for (var k = 0; ; k++)
        {
            var windowStart = k * options.Stride;
            if (windowStart > last)
            {
                break;
            }

            var windowEnd = windowStart + options.WindowLength;
            ids.Clear();
            foreach (var (id, midpoint) in midpoints)
            {
                if (midpoint >= windowStart && midpoint < windowEnd)
                {
                    ids.Add(id);
                }
            }

            if (ids.Count == 0)
            {
                continue;
            }

            // One window per contiguous run the grid position holds. In time order every
            // position holds exactly one; a hand-edited file can scatter a position's segments,
            // and each scatter is its own citable run.
            var runStart = ids[0];
            var runEnd = ids[0];
            for (var i = 1; i <= ids.Count; i++)
            {
                if (i < ids.Count && previousNonEmpty[ids[i]] == runEnd)
                {
                    runEnd = ids[i];
                    continue;
                }

                AddRun(runStart, runEnd);

                if (i < ids.Count)
                {
                    runStart = ids[i];
                    runEnd = ids[i];
                }
            }
        }

        return windows;

        void AddRun(int first, int last)
        {
            // Sparse audio can put the same segment run in several grid positions.
            if (seen.Add((first, last)))
            {
                windows.Add(FromRun(document, first, last));
            }
        }
    }

    /// <summary>
    /// The window for an explicit 1-based segment run — the same construction retrieval uses,
    /// exposed so a caller resolving a citation can render the run it names.
    /// </summary>
    /// <remarks>
    /// A labelled segment opens with its speaker — <c>Speaker 1: …</c>, or the reader's name
    /// where the document carries one — written once per turn, not once per segment. The
    /// maintainer's decision of 2026-08-30, reversing 2026-08-24's: the model may now say who
    /// said a thing, so the evidence has to say it first. An unlabelled transcript renders
    /// byte-identically to what it always did. Rendering and quote checks use the same word
    /// boundaries when a segment contains different voices. Unattributed speech in a labelled
    /// run is marked so it cannot look like a continuation of the previous speaker.
    /// </remarks>
    public static TranscriptWindow FromRun(TranscriptDocument document, int firstSegment, int lastSegment)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentOutOfRangeException.ThrowIfLessThan(firstSegment, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(lastSegment, firstSegment);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lastSegment, document.Segments.Count);

        var parts = new List<(string Text, string? Speaker)>();
        for (var i = firstSegment - 1; i < lastSegment; i++)
        {
            var segment = document.Segments[i];
            if (!segment.IsEmpty)
            {
                foreach (var (text, speaker) in CitationValidator.SegmentSpeechParts(segment, includeTidyReplacements: true))
                {
                    parts.Add((text ?? segment.Text.Trim(), speaker));
                }
            }
        }

        var hasAttribution = parts.Any(part => part.Speaker is not null)
            || document.Segments.Skip(firstSegment - 1).Take(lastSegment - firstSegment + 1)
                .Any(segment => segment.Speaker is not null || segment.Words.Any(word => word.Speaker is not null));
        var run = new List<string>(parts.Count);
        List<string>? searchable = null;
        List<string>? numberedSpeakers = null;
        foreach (var (text, speaker) in parts)
        {
            var voice = speaker ?? "Unknown speaker";
            if (hasAttribution && (run.Count == 0 || speaker != parts[run.Count - 1].Speaker))
            {
                var label = SearchTokenizer.Tokenize(voice);
                var numbered = label is ["speaker", var id] && id.All(char.IsDigit);
                var synthetic = numbered || label is ["unknown", "speaker"] or ["speaker"]
                    || (label is [var number] && number.All(char.IsDigit));
                if (synthetic)
                {
                    searchable ??= [.. run];
                }
                if (numbered)
                {
                    (numberedSpeakers ??= []).Add(label[1]);
                }
                run.Add(voice + ": " + text);
                searchable?.Add(synthetic ? text : run[^1]);
            }
            else
            {
                run.Add(text);
                searchable?.Add(text);
            }
        }

        return new TranscriptWindow
        {
            FirstSegment = firstSegment,
            LastSegment = lastSegment,
            Start = document.Segments[firstSegment - 1].Start,
            End = document.Segments[lastSegment - 1].End,
            Text = string.Join(' ', run),
            TextWithoutGenericLabels = searchable is null ? null : string.Join(' ', searchable),
            NumberedSpeakers = numberedSpeakers is null ? null : string.Join(' ', numberedSpeakers.Distinct()),
        };
    }
}
