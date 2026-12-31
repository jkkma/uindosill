using System.Globalization;
using System.Text;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Formatting;

/// <summary>
/// Markdown transcript with a provenance header. The header is not decoration: quantisation
/// quality on this engine is measured on one corpus only (docs/UNPROVEN.md), so a transcript
/// that does not record which weights and backend produced it cannot be judged later.
/// </summary>
public sealed class MarkdownFormatter : ITranscriptFormatter
{
    public string Id => "md";

    public string DisplayName => "Markdown";

    public string FileExtension => ".md";

    public string Format(TranscriptDocument document, TranscriptFormatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        options ??= TranscriptFormatOptions.Default;

        var nl = options.NewLine;
        var builder = new StringBuilder();

        var title = string.IsNullOrWhiteSpace(document.SourceName) ? "Transcript" : document.SourceName;
        builder.Append("# ").Append(title).Append(nl).Append(nl);

        if (document.RecordingWarning is { } warning)
        {
            builder.Append("> **Warning** ").Append(Escape(warning)).Append(nl).Append(nl);
        }

        if (options.IncludeMetadata)
        {
            var rows = new List<(string Key, string Value)>();
            void AddRow(string key, string? value)
            {
                if (value is not null)
                {
                    rows.Add((key, value));
                }
            }

            AddRow("Duration", document.AudioDuration is { } duration ? Timecode.ToClock(duration) : null);
            AddRow("Model", document.ModelId);
            AddRow("Quantisation", document.Quantisation);
            AddRow("Backend", document.Backend?.ToString().ToLowerInvariant());
            AddRow("Speech detection", document.SpeechDetector);
            AddRow("Language", document.Language);
            AddRow("Real-time factor", document.RealTimeFactor?.ToString("0.###", CultureInfo.InvariantCulture));
            AddRow("Decode real-time factor", document.DecodeRealTimeFactor?.ToString("0.###", CultureInfo.InvariantCulture));
            AddRow("Speaker labels", document.SpeakerModelId);
            AddRow("Speaker warning", document.SpeakerCapacityWarning);
            AddRow("Speaker backend", document.SpeakerBackend?.ToString().ToLowerInvariant());
            AddRow("Speaker count requested", document.RequestedSpeakerCount?.ToString(CultureInfo.InvariantCulture));

            if (document.SpeakerFolds.Count > 0)
            {
                AddRow("Speaker folds", string.Join("; ", document.SpeakerFolds.Select(fold => fold.Describe())));
            }

            AddRow("Translated into", document.TranslatedTo);
            AddRow("Translation model", document.TranslationModelId);
            AddRow("Tidied by", document.TidyModelId);
            AddRow("Tidy backend", document.TidyBackend?.ToString().ToLowerInvariant());
            AddRow("Translation backend", document.TranslationBackend?.ToString().ToLowerInvariant());
            AddRow("Translation decode", document.TranslationDecode);

            if (rows.Count > 0)
            {
                builder.Append("| Field | Value |").Append(nl);
                builder.Append("|---|---|").Append(nl);
                foreach (var (key, value) in rows)
                {
                    builder.Append("| ").Append(key).Append(" | ").Append(Escape(value)).Append(" |").Append(nl);
                }

                builder.Append(nl);
            }
        }

        var unknown = document.UnattributedSpeakerLabel;
        foreach (var segment in document.Segments)
        {
            if (segment.IsEmpty)
            {
                continue;
            }

            if (options.IncludeTimestamps)
            {
                builder.Append("**[").Append(Timecode.ToClock(segment.Start)).Append("]** ");
            }

            if ((segment.Speaker ?? unknown) is { } speaker)
            {
                builder.Append("**").Append(Escape(speaker)).Append(":** ");
            }

            builder.Append(Escape(segment.Text.Trim())).Append(nl).Append(nl);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Escapes only the characters that would change the rendered structure. Transcripts are
    /// prose; escaping every Markdown metacharacter makes real speech unreadable.
    /// </summary>
    private static string Escape(string text) =>
        text.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
}
