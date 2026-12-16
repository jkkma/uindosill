using System.Text;
using System.Text.Json;
using Parakeet.Core.Formatting;
using Parakeet.Core.Text;
using Parakeet.Core.Transcription;

namespace Parakeet.Cli;

/// <summary>
/// Offline literal search over a transcript file: one timestamped line per matching segment, in
/// source order, with the speaker when the transcript recorded one. Unlike <c>retrieve</c>, nothing
/// is ranked and no window is built; this only answers where the text occurs.
/// </summary>
internal static class FindCommand
{
    public static int Run(CliContext context, ParsedCommandLine parsed)
    {
        if (parsed.Positionals.Count != 1)
        {
            context.WriteError("find needs exactly one transcript: the .json this tool wrote.");
            return ExitCodes.UsageError;
        }

        var transcriptPath = parsed.Positionals[0];

        var query = parsed.Value("query");
        if (query is null)
        {
            context.WriteError("find needs --query <text> to search for.");
            return ExitCodes.UsageError;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            context.WriteError("find needs a non-blank --query <text>.");
            return ExitCodes.UsageError;
        }

        if (!File.Exists(transcriptPath))
        {
            context.WriteError($"Transcript not found: {transcriptPath}");
            return ExitCodes.UsageError;
        }

        TranscriptDocument document;
        try
        {
            document = JsonTranscriptReader.Read(File.ReadAllText(transcriptPath));
        }
        catch (FormatException ex)
        {
            throw new CliUsageException($"{transcriptPath}: {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            throw new CliUsageException($"{transcriptPath}: {ex.Message}", ex);
        }

        // Source order is the order the segments were written, and the index is the position in
        // the transcript's own 'segments' array: that is what a reader uses to find the line again.
        var matches = new List<Match>();
        for (var index = 0; index < document.Segments.Count; index++)
        {
            var segment = document.Segments[index];
            if (TranscriptSearch.Contains(segment.Text, query))
            {
                matches.Add(new Match(index, segment));
            }
        }

        if (parsed.HasFlag("json"))
        {
            WriteJson(context, matches);
        }
        else
        {
            WriteText(context, matches);
        }

        return ExitCodes.Success;
    }

    private static void WriteText(CliContext context, IReadOnlyList<Match> matches)
    {
        foreach (var match in matches)
        {
            var segment = match.Segment;
            var builder = new StringBuilder();
            builder.Append('[').Append(Timecode.ToClock(segment.Start)).Append("] ");
            if (segment.Speaker is { } speaker)
            {
                builder.Append(speaker).Append(": ");
            }

            builder.Append(segment.Text);
            context.WriteLine(builder.ToString());
        }
    }

    private static void WriteJson(CliContext context, IReadOnlyList<Match> matches)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("matches");
            foreach (var match in matches)
            {
                var segment = match.Segment;
                writer.WriteStartObject();
                writer.WriteNumber("index", match.Index);
                writer.WriteNumber("start", Seconds(segment.Start));
                writer.WriteNumber("end", Seconds(segment.End));
                if (segment.Speaker is { } speaker)
                {
                    writer.WriteString("speaker", speaker);
                }
                else
                {
                    writer.WriteNull("speaker");
                }

                writer.WriteString("text", segment.Text);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        context.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    // Six decimals of a second is a microsecond, the precision the other CLI commands' JSON
    // uses; a transcript file carries milliseconds, which this represents exactly.
    private static double Seconds(TimeSpan value) => Math.Round(value.TotalSeconds, 6);

    private readonly record struct Match(int Index, TranscriptSegment Segment);
}
