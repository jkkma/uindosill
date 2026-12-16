using System.Globalization;
using System.Text;
using System.Text.Json;
using Parakeet.Core.Answers;
using Parakeet.Core.Formatting;
using Parakeet.Core.Retrieval;

namespace Parakeet.Cli;

/// <summary>
/// Prints the evidence windows a standalone retrieval-mode Ask would receive. The overlapping
/// BM25 index remains available for comparison with earlier recall runs.
/// </summary>
internal static class RetrieveCommand
{
    public static int Run(CliContext context, ParsedCommandLine parsed)
    {
        if (parsed.Positionals.Count != 1)
        {
            context.WriteError("retrieve needs exactly one transcript: the .json this tool wrote.");
            return ExitCodes.UsageError;
        }

        var transcriptPath = parsed.Positionals[0];
        if (!File.Exists(transcriptPath))
        {
            context.WriteError($"Transcript not found: {transcriptPath}");
            return ExitCodes.UsageError;
        }

        var questions = parsed.Values("question");
        if (questions.Count == 0)
        {
            context.WriteError("retrieve needs at least one --question.");
            return ExitCodes.UsageError;
        }

        var wide = parsed.HasFlag("wide");
        var baseline = wide || parsed.HasFlag("bm25");
        var selection = wide ? "bm25-wide" : baseline ? "bm25" : "ask";
        var top = baseline ? 10 : AskEvidenceSelector.DefaultWindowCount;
        if (parsed.Value("top") is { Length: > 0 } topText)
        {
            if (!int.TryParse(topText, NumberStyles.Integer, CultureInfo.InvariantCulture, out top) || top < 1 || top > 1000)
            {
                context.WriteError($"--top needs an integer between 1 and 1000, got '{topText}'.");
                return ExitCodes.UsageError;
            }
        }

        Core.Transcription.TranscriptDocument document;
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

        var options = wide ? TranscriptWindowOptions.Wide
            : baseline ? TranscriptWindowOptions.Default : TranscriptWindowOptions.Cover;
        var windows = TranscriptWindowBuilder.Build(document, options);
        var retriever = baseline ? new Bm25Retriever(windows) : null;

        // An empty hit list is a real answer — it is what the abstain path is made of — so a
        // question nothing matches still succeeds; the caller reads the empty array.
        var results = new List<(string Question, IReadOnlyList<EvidenceHit> Hits)>();
        foreach (var question in questions)
        {
            var hits = retriever is not null
                ? retriever.Retrieve(question, top).Select(hit => new EvidenceHit(hit.Window, hit.Score)).ToArray()
                : AskEvidenceSelector.Select(windows, question, top).Select(window => new EvidenceHit(window)).ToArray();
            results.Add((question, hits));
        }

        if (parsed.HasFlag("json"))
        {
            WriteJson(context, transcriptPath, document.Segments.Count, windows.Count, options, selection, top, results);
        }
        else
        {
            WriteText(context, document.Segments.Count, windows.Count, options, selection, results);
        }

        return ExitCodes.Success;
    }

    private static void WriteJson(
        CliContext context,
        string transcriptPath,
        int segmentCount,
        int windowCount,
        TranscriptWindowOptions options,
        string selection,
        int top,
        List<(string Question, IReadOnlyList<EvidenceHit> Hits)> results)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("transcript", Path.GetFullPath(transcriptPath));
            writer.WriteString("selection", selection);
            writer.WriteNumber("segments", segmentCount);
            writer.WriteNumber("windows", windowCount);
            writer.WriteNumber("windowSeconds", options.WindowLength.TotalSeconds);
            writer.WriteNumber("strideSeconds", options.Stride.TotalSeconds);
            writer.WriteNumber("top", top);
            writer.WriteStartArray("results");
            foreach (var (question, hits) in results)
            {
                writer.WriteStartObject();
                writer.WriteString("question", question);
                writer.WriteStartArray("hits");
                for (var rank = 0; rank < hits.Count; rank++)
                {
                    var hit = hits[rank];
                    writer.WriteStartObject();
                    writer.WriteNumber("rank", rank + 1);
                    writer.WriteString("citation", hit.Window.CitationId);
                    writer.WriteNumber("firstSegment", hit.Window.FirstSegment);
                    writer.WriteNumber("lastSegment", hit.Window.LastSegment);
                    writer.WriteNumber("startSec", Math.Round(hit.Window.Start.TotalSeconds, 6));
                    writer.WriteNumber("endSec", Math.Round(hit.Window.End.TotalSeconds, 6));
                    if (hit.Score is { } score)
                    {
                        writer.WriteNumber("score", Math.Round(score, 6));
                    }
                    else
                    {
                        writer.WriteNull("score");
                    }
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        context.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static void WriteText(
        CliContext context,
        int segmentCount,
        int windowCount,
        TranscriptWindowOptions options,
        string selection,
        List<(string Question, IReadOnlyList<EvidenceHit> Hits)> results)
    {
        context.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{selection}: {segmentCount} segments in {windowCount} windows of ~{options.WindowLength.TotalSeconds:0} s at {options.Stride.TotalSeconds:0} s stride"));
        foreach (var (question, hits) in results)
        {
            context.WriteLine();
            context.WriteLine($"? {question}");
            if (hits.Count == 0)
            {
                context.WriteLine("  no window matches: the abstain path's input, not an error");
                continue;
            }

            for (var rank = 0; rank < hits.Count; rank++)
            {
                var hit = hits[rank];
                var preview = hit.Window.Preview(80);
                var score = hit.Score is { } value ? string.Create(CultureInfo.InvariantCulture, $"  {value,8:F3}") : "";
                context.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {rank + 1,2}. {hit.Window.CitationId,-12} [{Timecode.ToClock(hit.Window.Start)}–{Timecode.ToClock(hit.Window.End)}]{score}  {preview}"));
            }
        }
    }

    private sealed record EvidenceHit(TranscriptWindow Window, double? Score = null);
}
