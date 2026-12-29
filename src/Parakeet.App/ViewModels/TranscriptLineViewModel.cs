using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Parakeet.Core.Text;
using Parakeet.Core.Transcription;

namespace Parakeet.App.ViewModels;

/// <summary>
/// A line's words, the term to pick out inside them, and the word being spoken right now, as one
/// value.
/// </summary>
/// <remarks>
/// One value rather than three bindings, because a highlight is a function of all of them and a
/// converter can only be handed one thing. It exists so the view models stay free of Avalonia's
/// text types: this says <em>what</em> to mark, and <c>HighlightConverter</c> in the view turns it
/// into the runs a <c>TextBlock</c> draws.
/// </remarks>
/// <param name="Text">The line as it is drawn.</param>
/// <param name="Term">What a search is looking for, or null.</param>
/// <param name="SpokenStart">Where the word being spoken starts in <paramref name="Text"/>.</param>
/// <param name="SpokenLength">How long it is, or 0 when no word is being spoken.</param>
public sealed record TextHighlight(string Text, string? Term, int SpokenStart = 0, int SpokenLength = 0);

/// <summary>One line of a transcript, as the window draws it: a speaker chip and the words.</summary>
/// <remarks>
/// <para>
/// This exists beside <see cref="JobViewModel.Transcript"/> rather than replacing it, and the two
/// are not redundant. The string is what a person copies out of the window, and it is what the
/// tests hold to the "Speaker 1: " shape; this is what the window draws, where the speaker is a
/// chip rather than a prefix. Building the chips by re-parsing the string would mean inventing a
/// parser for text that legitimately contains colons.
/// </para>
/// <para>
/// It carries its own start and end, which the Transcribe tab does not draw and the Ask tab is
/// built on: there, a segment is a place in the recording rather than a paragraph, and clicking it
/// seeks. The times come off the <c>TranscriptSegment</c> unchanged — the window never computes a
/// timestamp of its own, which is the rule <c>docs/V2-ASK-THE-TRANSCRIPT.md</c> sets for citations
/// and applies just as well to the transcript they cite.
/// </para>
/// <para>
/// A line was one segment until 2026-08-23, and is one <em>sentence</em> of a segment now where
/// the segment's word timings can tell its sentences apart — see <see cref="LinesFor"/>. The times
/// are still the engine's: a sentence starts at its first word and ends at its last, and the
/// first and last sentences keep the segment's own bounds. A segment whose sentences cannot be
/// timed apart — no words, which is every translated segment — is one line as it always was.
/// </para>
/// <para>
/// It carries the segment's <em>word</em> times too, which is what lets the Ask tab mark the one
/// word being said inside the line being played. Those come off the <c>TranscriptWord</c> list
/// unchanged for the same reason, and where the engine reported none — or where the words do not
/// spell the text — nothing is marked rather than a word's position being guessed from how far
/// through the line the playhead is. That guess is exactly what <c>WordTimedVttFormatter</c>
/// refuses to write, calling it "a worthless guess about when a word is spoken".
/// </para>
/// </remarks>
public sealed partial class TranscriptLineViewModel : ObservableObject
{
    /// <summary>
    /// Where each of this line's words sits inside <see cref="Text"/>, and when it is said.
    /// Empty when the engine reported no word timings, which is a whole transcript at a time.
    /// </summary>
    private readonly WordSpan[] _spans;

    /// <summary>
    /// Whether the recording is inside this segment right now. Drives the highlight in the Ask
    /// tab, and is false everywhere else — nothing on the Transcribe tab is playing.
    /// </summary>
    /// <remarks>
    /// Observable, which is what makes this class an <see cref="ObservableObject"/> at all. The
    /// rest of it is immutable and stays that way: a line's words and its times are a property of
    /// the transcript, and only "is this the one being played" belongs to the moment.
    /// </remarks>
    [ObservableProperty]
    private bool _isActive;

    /// <summary>
    /// Which of this line's words is being said right now, as an index into its own timings, or
    /// -1 for none. <see cref="WordAt"/> is what answers it; nothing else should set it.
    /// </summary>
    /// <remarks>
    /// An index rather than the word itself, because what the view needs is where the word is in
    /// the text and not what it says — the text is already there, and re-sending it would be a
    /// second copy of the line's own words that could disagree with the first.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Marked))]
    private int _spokenWord = -1;

    /// <summary>
    /// What to pick out inside this line, or null to draw it plain.
    /// </summary>
    /// <remarks>
    /// Set only on lines that actually contain the term, and cleared off them when it changes. A
    /// search that wrote the term onto every line would rebuild every paragraph in the transcript
    /// on every keystroke — fifteen hundred of them on a three-hour recording, all but a handful
    /// re-rendering to exactly what they already said.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Marked))]
    private string? _searchTerm;

    /// <summary>Whether this is the hit the search is standing on, as opposed to one of the rest.</summary>
    [ObservableProperty]
    private bool _isCurrentMatch;

    /// <summary>
    /// True on a spoken line the tidy has not yet reached: the transcript area draws it at once
    /// and swaps the tidied line in when it lands, and until then this is what tells a reader a
    /// raw line from a tidied one (the maintainer's decision, 2026-09-01). Never true on a
    /// finished row.
    /// </summary>
    [ObservableProperty]
    private bool _isProvisional;

    public TranscriptLineViewModel(
        SpeakerViewModel? voice,
        string text,
        TimeSpan start,
        TimeSpan end,
        IReadOnlyList<TranscriptWord>? words = null)
    {
        Voice = voice;

        // Drawn without its sentence-final full stop, the way a subtitle is — asked for on
        // 2026-08-23, and the rule (only `.`, never `?`, `!` or an ellipsis) is TrailingStop's, the
        // same one the cue builder applies to every exported cue. The document keeps the stop; this
        // is the line as it is drawn, and the last word is located without it below.
        Text = Parakeet.Core.Formatting.TrailingStop.Strip(text);
        Start = start;
        End = end;
        _spans = Locate(Text, words);
    }

    /// <summary>
    /// The lines <paramref name="segment"/> is drawn as: one per sentence its word timings can tell
    /// apart, or the segment whole when they cannot — which is every segment without words, so a
    /// translated transcript keeps one line per segment. An empty piece is no line at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one place a segment becomes lines, for both the pane that fills while a file is still
    /// decoding and the rebuild when it finishes, so the two cannot disagree about where a line
    /// breaks — a transcript that re-cut itself the moment the decode ended would read as a defect.
    /// </para>
    /// <para>
    /// Why the segment is cut at all, and why only here and not in the transcript itself, is on
    /// <see cref="SentenceSplitter"/>. The short form: a segment is what the voice-activity detector
    /// cut, and on a recording with music under the speech that is the whole thirty-second cap, nine
    /// sentences lit up as one block for half a minute. The segment stays what it was — it is the
    /// citation unit and the unit every recorded figure counts — and this reads it by the sentence.
    /// </para>
    /// </remarks>
    internal static IEnumerable<TranscriptLineViewModel> LinesFor(TranscriptSegment segment, SpeakerViewModel? voice)
    {
        ArgumentNullException.ThrowIfNull(segment);

        foreach (var piece in SentenceSplitter.Split(segment))
        {
            if (piece.IsEmpty)
            {
                continue;
            }

            yield return new TranscriptLineViewModel(voice, piece.Text.Trim(), piece.Start, piece.End, piece.Words);
        }
    }

    /// <summary>
    /// The voice this segment belongs to, or null on a transcript that was never labelled.
    /// </summary>
    /// <remarks>
    /// A reference rather than a copy of the name and the colour, and that is the whole of what
    /// makes a speaker renameable. Every line of one speaker points at one
    /// <see cref="SpeakerViewModel"/>, so the chip binds through it — <c>{Binding Voice.Name}</c> —
    /// and a rename raises one notification that exactly those lines are listening to. Copied onto
    /// each line instead, a rename would mean walking fifteen hundred rows to change four facts,
    /// and the copies could drift apart.
    /// </remarks>
    public SpeakerViewModel? Voice { get; }

    /// <summary>The speaker's name as the window shows it, or null on an unlabelled transcript.</summary>
    /// <remarks>
    /// Reads through <see cref="Voice"/> rather than holding a string, so it follows a rename. It
    /// raises nothing of its own: a binding that needs to follow the name binds
    /// <c>Voice.Name</c>, and one bound to this would draw once and never again. What it is for is
    /// the tests and the exporters, which read it once.
    /// </remarks>
    public string? Speaker => Voice?.Name;

    public string Text { get; }

    /// <summary>Where this segment starts in the recording.</summary>
    public TimeSpan Start { get; }

    /// <summary>Where it ends. Used to decide which line is being played, not drawn anywhere.</summary>
    public TimeSpan End { get; }

    /// <summary>The start as the window writes it — the label on the cue you click to seek.</summary>
    public string Timestamp => Timecode.Format(Start);

    /// <summary>Whether this line has word timings at all, and so can mark a word being said.</summary>
    public bool HasWordTimings => _spans.Length > 0;

    /// <summary>The words, what to pick out in them, and which one is being said — what the view draws.</summary>
    public TextHighlight Marked =>
        SpokenWord >= 0 && SpokenWord < _spans.Length
            ? new(Text, SearchTerm, _spans[SpokenWord].Start, _spans[SpokenWord].Length)
            : new(Text, SearchTerm);

    /// <summary>
    /// Which word <paramref name="position"/> is inside, as an index for <see cref="SpokenWord"/>,
    /// or -1 when the playhead has not reached this line's first word.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The last word that has <em>started</em>, rather than the word whose own span contains the
    /// position. The two differ across the gap between one word and the next, and the difference
    /// is visible: at a tick every 100 ms, a rule that lit nothing in the gaps would blink the
    /// mark off between words on a normal sentence and off for a second at every pause. Holding
    /// the last word until the next one begins draws no word ahead of the moment being played,
    /// which is the rule <c>docs/PHASES.md</c> sets for the word-by-word view, and it is what
    /// <c>scripts/preview-words-vtt.html</c> — this repository's own prototype of the mark, and
    /// WebVTT's <c>:past</c>/<c>:future</c> beneath it — already does.
    /// </para>
    /// <para>
    /// Linear over the line's own words rather than a binary search: a segment is a sentence or
    /// two, so this is a handful of comparisons, and it runs on one line per tick rather than on
    /// the transcript.
    /// </para>
    /// </remarks>
    public int WordAt(TimeSpan position)
    {
        var found = -1;

        for (var i = 0; i < _spans.Length && _spans[i].From <= position; i++)
        {
            found = i;
        }

        return found;
    }

    /// <summary>Whether transcript search finds <paramref name="term"/> in this line.</summary>
    public bool Mentions(string? term) => TranscriptSearch.Contains(Text, term);

    /// <summary>
    /// Which of the eight chip styles this speaker gets, or -1 when there is no speaker.
    /// </summary>
    /// <remarks>
    /// Eight since 2026-08-27 — the four-speaker ceiling was the retired ONNX diariser's, and the
    /// pyannote pipeline that replaced it has no cap, so a ninth speaker wraps back to the first
    /// style (see <see cref="JobViewModel"/>). The index is assigned in order of first appearance
    /// in the transcript, which is also the order the diariser numbers speakers in.
    /// </remarks>
    public int Chip => Voice?.Chip ?? -1;

    public bool HasSpeaker => Voice is not null;

    /// <summary>Whether <paramref name="position"/> falls inside this segment.</summary>
    /// <remarks>
    /// Half-open, so two segments that touch cannot both claim the instant between them. A
    /// zero-length segment — which a decode can produce — matches nothing and simply never
    /// highlights, rather than matching everything from its start onward.
    /// </remarks>
    public bool Contains(TimeSpan position) => position >= Start && position < End;

    /// <summary>Where one word sits inside the line, and when it is said.</summary>
    private readonly record struct WordSpan(int Start, int Length, TimeSpan From);

    /// <summary>
    /// Finds each word inside <paramref name="text"/>, in order, so a time can be turned into a
    /// place in the line.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Located rather than assumed. Joining the words with single spaces reproduces the segment's
    /// text on almost every segment this pipeline produces — <c>SpeakerAssignment</c> checks
    /// exactly that before it cuts a segment on a speaker change — but "almost every" is not
    /// every, and the failure of assuming it is silent: every word after the first disagreement
    /// lights up one word early, which looks like a transcript rather than like a bug.
    /// </para>
    /// <para>
    /// So each word is searched for from where the last one ended, at a word boundary, and one
    /// that is not there is skipped without moving the cursor — the words around it keep their
    /// places and it simply never lights. Forward-only, so a mark can never walk backwards through
    /// a line; boundary-aligned, so "read" cannot land inside "reader".
    /// </para>
    /// </remarks>
    private static WordSpan[] Locate(string text, IReadOnlyList<TranscriptWord>? words)
    {
        if (words is not { Count: > 0 })
        {
            return [];
        }

        var spans = new List<WordSpan>(words.Count);
        var at = 0;

        for (var i = 0; i < words.Count; i++)
        {
            var token = words[i].Text.Trim();

            // The line lost its sentence-final full stop on the way into Text, and the last word is
            // the one that carried it — so it is looked for without it, or it would never light.
            if (i == words.Count - 1)
            {
                token = Parakeet.Core.Formatting.TrailingStop.Strip(token);
            }

            if (token.Length == 0)
            {
                continue;
            }

            var found = IndexOfToken(text, token, at);

            if (found < 0)
            {
                continue;
            }

            spans.Add(new WordSpan(found, token.Length, words[i].Start));
            at = found + token.Length;
        }

        return [.. spans];
    }

    /// <summary>
    /// The first occurrence of <paramref name="token"/> at or after <paramref name="from"/> that is
    /// not part of a longer word, or -1.
    /// </summary>
    private static int IndexOfToken(string text, string token, int from)
    {
        for (var at = from; at <= text.Length - token.Length; )
        {
            var found = text.IndexOf(token, at, StringComparison.Ordinal);

            if (found < 0)
            {
                return -1;
            }

            if (IsTokenBoundary(text, found) && IsTokenBoundary(text, found + token.Length))
            {
                return found;
            }

            at = found + 1;
        }

        return -1;
    }

    private static bool IsTokenBoundary(string text, int index)
    {
        if (index == 0 || index == text.Length)
        {
            return true;
        }

        Rune.DecodeLastFromUtf16(text.AsSpan(0, index), out var left, out _);
        Rune.DecodeFromUtf16(text.AsSpan(index), out var right, out _);
        if (Rune.GetUnicodeCategory(right) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
        {
            return false;
        }

        return !Rune.IsLetterOrDigit(left) || !Rune.IsLetterOrDigit(right)
            || IsUnspacedLetter(left) || IsUnspacedLetter(right);
    }

    private static bool IsUnspacedLetter(Rune rune) => Rune.IsLetter(rune) && rune.Value is
        >= 0x1100 and <= 0x11FF or >= 0x3040 and <= 0x30FF or >= 0x3130 and <= 0x318F
        or >= 0x31F0 and <= 0x31FF or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF
        or >= 0xA960 and <= 0xA97F or >= 0xAC00 and <= 0xD7FF or >= 0xF900 and <= 0xFAFF
        or >= 0xFF66 and <= 0xFF9F or >= 0x1AFF0 and <= 0x1B16F or >= 0x20000 and <= 0x2FA1F
        or >= 0x30000 and <= 0x3347F;
}
