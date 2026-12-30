using System.Text;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Formatting;

/// <summary>
/// WebVTT subtitles carrying an inline timestamp per word, which is what a player needs to
/// highlight the word being spoken inside a line of context.
/// </summary>
/// <remarks>
/// <para>
/// The payload is the plain <see cref="VttFormatter"/> payload with tags inserted into it and
/// nothing else changed: strip every <c>&lt;…&gt;</c> from this output and it is byte-identical to
/// the <c>vtt</c> output for the same document, header and cue numbering included. A test asserts
/// it, and it is the invariant that catches a word landing against the wrong line after a wrap —
/// the one failure in this format that produces a file which looks entirely correct.
/// </para>
/// <para>
/// Each word is wrapped in a <c>&lt;c&gt;</c> span. That is not decoration and it is not optional:
/// the WebVTT specification's own styling table records that bare text between timestamps matches
/// neither <c>::cue(:past)</c> nor <c>::cue(:future)</c> — its example is annotated <i>"No match
/// (no elements)"</i> — because those pseudo-classes select elements and a run of text between two
/// timestamps is not one. Without a span per word the highlight this format exists for cannot be
/// styled at all.
/// </para>
/// <para>
/// Cue text and speaker names use the plain formatter's escaping, so literal markup stays text
/// in both outputs. Only the generated class spans and timestamps are emitted as tags.
/// </para>
/// </remarks>
public sealed class WordTimedVttFormatter : ITranscriptFormatter
{
    public string Id => "vtt-words";

    public string DisplayName => "WebVTT subtitles with word timings";

    /// <summary>
    /// Deliberately not <c>.vtt</c>. Asking for <c>-f vtt,vtt-words</c> with one extension between
    /// them collides in <c>TranscriptWriter.ResolvePath</c>, and under the default rename policy
    /// the second one lands as <c>name (2).vtt</c> with nothing to say which is which.
    /// </summary>
    public string FileExtension => ".words.vtt";

    public string Format(TranscriptDocument document, TranscriptFormatOptions? options = null) =>
        VttFormatter.Format(document, options, wordTimed: true);

    /// <summary>Checks for usable source times aligned with the text of at least one cue.</summary>
    public static bool HasUsableWordTimings(TranscriptDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Segments.Any(segment => !segment.IsEmpty
            && SubtitleCueBuilder.WordsCanTimeCues(segment)
            && segment.Words.Any(word => word.End > word.Start));
    }

    /// <summary>
    /// Writes the cue payload as <c>&lt;c&gt;word&lt;/c&gt;</c> spans separated by a timestamp
    /// apiece, the first word of the cue taking no timestamp.
    /// </summary>
    /// <remarks>
    /// The first word takes none because a timestamp equal to the cue's own start is a semantic
    /// no-op — the cue is already displayed — and is exactly what FFmpeg's validator rejects. Its
    /// span is still emitted, so it becomes <c>:past</c> once the second timestamp elapses.
    /// </remarks>
    internal static void AppendTimedLines(StringBuilder builder, SubtitleCue cue, string newLine)
    {
        // Compared as whole truncated milliseconds rather than as TimeSpans, because a parser
        // compares what was written down. Two words 300 microseconds apart are strictly increasing
        // as TimeSpans and render to the same millisecond, and FFmpeg's reader rejects an inline
        // timestamp that is not strictly greater than the one before it.
        var cueEnd = Milliseconds(cue.End);
        var previous = Milliseconds(cue.Start);
        var isFirstWord = true;

        for (var line = 0; line < cue.LineWords.Count; line++)
        {
            if (line > 0)
            {
                builder.Append(newLine);
            }

            var words = cue.LineWords[line];
            for (var i = 0; i < words.Count; i++)
            {
                if (!isFirstWord)
                {
                    var at = Milliseconds(words[i].Start);

                    // Skipped, not nudged into range, when Tidy has moved the cue out from under
                    // it: the word keeps its place in the text and simply lights up with the one
                    // before it. Clamping instead would write a timestamp into the file that the
                    // model never produced, to satisfy a constraint the model was not consulted
                    // about. Strictly inside the cue and strictly increasing is the whole rule.
                    if (at > previous && at < cueEnd)
                    {
                        builder.Append('<').Append(Timecode.ToVtt(words[i].Start)).Append('>');
                        previous = at;
                    }

                    if (i > 0)
                    {
                        builder.Append(' ');
                    }
                }

                builder.Append("<c>").Append(VttFormatter.EscapeText(words[i].Text.Trim())).Append("</c>");
                isFirstWord = false;
            }
        }

        builder.Append(newLine);
    }

    /// <summary>
    /// Whole milliseconds, truncated and floored at zero — the value <see cref="Timecode.ToVtt"/>
    /// will render, so that ordering is decided on the bytes rather than on what they came from.
    /// </summary>
    private static long Milliseconds(TimeSpan value) =>
        value <= TimeSpan.Zero ? 0 : value.Ticks / TimeSpan.TicksPerMillisecond;
}
