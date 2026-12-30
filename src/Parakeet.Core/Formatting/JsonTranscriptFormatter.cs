using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Formatting;

/// <summary>
/// Machine-readable transcript with timestamps. Written with <see cref="Utf8JsonWriter"/>
/// rather than a serialiser so the property order and number rounding are part of the
/// contract instead of an artefact of reflection.
/// </summary>
public sealed class JsonTranscriptFormatter : ITranscriptFormatter
{
    public string Id => "json";

    public string DisplayName => "JSON with timestamps";

    public string FileExtension => ".json";

    public string Format(TranscriptDocument document, TranscriptFormatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        options ??= TranscriptFormatOptions.Default;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            writer.WriteStartObject();

            // Missing audio affects the meaning of the text, even when provenance is omitted.
            WriteOptionalString(writer, "recordingWarning", document.RecordingWarning);

            if (options.IncludeMetadata)
            {
                writer.WriteString("source", document.SourceName);
                writer.WriteString("model", document.ModelId);
                writer.WriteString("quantisation", document.Quantisation);
                writer.WriteString("backend", document.Backend?.ToString().ToLowerInvariant());
                writer.WriteString("language", document.Language);
                WriteSecondsOrNull(writer, "audioDurationSec", document.AudioDuration);
                WriteSecondsOrNull(writer, "processingSec", document.ProcessingTime);

                if (document.RealTimeFactor is { } rtf)
                {
                    writer.WriteNumber("realTimeFactor", Round(rtf, 4));
                }

                // Measured decode time alone, or null when the engine did not report it.
                WriteSecondsOrNull(writer, "decodeSec", document.DecodeTime);

                if (document.DecodeRealTimeFactor is { } decodeRtf)
                {
                    writer.WriteNumber("decodeRealTimeFactor", Round(decodeRtf, 4));
                }

                WriteOptionalString(writer, "speechDetector", document.SpeechDetector);

                WriteOptionalString(writer, "speakerModel", document.SpeakerModelId);
                WriteOptionalString(writer, "speakerCapacityWarning", document.SpeakerCapacityWarning);

                // The provider that actually labelled the speakers is known after load.
                WriteOptionalString(writer, "speakerBackend", document.SpeakerBackend?.ToString().ToLowerInvariant());

                // The embedding runtime can differ from the segmentation provider.
                if (document.SpeakerEmbeddingBackend is { Length: > 0 } speakerEmbeddingBackend)
                {
                    writer.WriteString("speakerEmbeddingBackend", speakerEmbeddingBackend);
                }

                // Preserve the requested count even when it produced no folds.
                if (document.RequestedSpeakerCount is { } requestedSpeakers)
                {
                    writer.WriteNumber("requestedSpeakerCount", requestedSpeakers);
                }

                // Fold IDs are the labeller's clusters before display renaming. The overlap
                // and runner-up describe the evidence behind each merge.
                if (document.SpeakerFolds.Count > 0)
                {
                    writer.WriteStartArray("speakerFolds");
                    foreach (var fold in document.SpeakerFolds)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("from", fold.Dropped);
                        writer.WriteString("into", fold.Kept);
                        writer.WriteNumber("overlapSec", Round(fold.OverlapSeconds, 3));

                        // Explicitly null rather than absent when the merged pair was the only pair
                        // there was: "there was nothing to compare it with" is a different answer
                        // to a reader than a key they have to guess the meaning of missing.
                        if (fold.RunnerUpSeconds is { } runnerUp)
                        {
                            writer.WriteNumber("runnerUpSec", Round(runnerUp, 3));
                        }
                        else
                        {
                            writer.WriteNull("runnerUpSec");
                        }

                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                WriteOptionalString(writer, "translatedTo", document.TranslatedTo);

                WriteOptionalString(writer, "translationModel", document.TranslationModelId);

                WriteOptionalString(writer, "translationBackend", document.TranslationBackend?.ToString().ToLowerInvariant());

                WriteOptionalString(writer, "translationDecode", document.TranslationDecode);

                WriteOptionalString(writer, "tidyModel", document.TidyModelId);

                WriteOptionalString(writer, "tidyBackend", document.TidyBackend?.ToString().ToLowerInvariant());

                if (document.TidyRefusedSegments is { } tidyRefused)
                {
                    writer.WriteNumber("tidyRefusedSegments", tidyRefused);
                }
            }

            writer.WriteString("text", document.Text);

            writer.WriteStartArray("segments");
            foreach (var segment in document.Segments)
            {
                writer.WriteStartObject();
                writer.WriteNumber("start", Seconds(segment.Start));
                writer.WriteNumber("end", Seconds(segment.End));
                writer.WriteString("text", segment.Text);

                WriteOptionalString(writer, "speaker", segment.Speaker);

                if (segment.MeanConfidence is { } confidence)
                {
                    writer.WriteNumber("conf", Round(confidence, 4));
                }

                if (segment.Words.Count > 0)
                {
                    writer.WriteStartArray("words");
                    foreach (var word in segment.Words)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("w", word.Text);
                        writer.WriteNumber("start", Seconds(word.Start));
                        writer.WriteNumber("end", Seconds(word.End));
                        if (word.Confidence is { } wordConfidence)
                        {
                            writer.WriteNumber("conf", Round(wordConfidence, 4));
                        }

                        WriteOptionalString(writer, "speaker", word.Speaker);

                        // Preserve the spoken form when cleanup replaced this word.
                        WriteOptionalString(writer, "replacedFrom", word.ReplacedFrom);

                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            // Raw labeller turns are distinct from word-level speaker assignment.
            if (document.SpeakerTurns.Count > 0)
            {
                writer.WriteStartArray("speakerTurns");
                foreach (var turn in document.SpeakerTurns)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("start", Seconds(turn.Start));
                    writer.WriteNumber("end", Seconds(turn.End));
                    writer.WriteString("speaker", turn.Speaker);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        return options.NewLine == "\n" ? json : json.ReplaceLineEndings(options.NewLine);
    }

    private static void WriteOptionalString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteSecondsOrNull(Utf8JsonWriter writer, string name, TimeSpan? value)
    {
        if (value is { } span)
        {
            writer.WriteNumber(name, Seconds(span));
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    // Three decimals, matching the millisecond resolution the engine reports. Anything
    // beyond that is noise dressed up as precision.
    private static decimal Seconds(TimeSpan value) => Round(value.TotalSeconds, 3);

    private static decimal Round(double value, int digits) =>
        Math.Round((decimal)value, digits, MidpointRounding.AwayFromZero);

    private static decimal Round(float value, int digits) =>
        Math.Round((decimal)value, digits, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The writer's three-decimal seconds in the pin's rendering — <c>0.######</c>, so no
    /// trailing zeros — which is how <c>scripts/measure-answers.ps1</c> re-renders the JSON it
    /// hashes. <see cref="Transcription.TranscriptDocument.SegmentsSha256"/> hashes through this
    /// method so the in-memory document and its JSON export hash identically: tick-exact times
    /// hashed directly disagreed with the exported three-decimal ones on any segment boundary
    /// off the millisecond grid, which the last segment of nearly every real recording is
    /// (found 2026-08-30).
    /// </summary>
    internal static string FormatSeconds(TimeSpan value) =>
        Seconds(value).ToString("0.######", CultureInfo.InvariantCulture);
}
