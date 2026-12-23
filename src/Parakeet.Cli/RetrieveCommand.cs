using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Parakeet.Core.Answers;
using Parakeet.Core.Formatting;
using Parakeet.Core.Retrieval;
using Parakeet.Engine.LlamaServer;

namespace Parakeet.Cli;

/// <summary>
/// Prints the evidence windows a standalone retrieval-mode Ask would receive. The overlapping
/// BM25 index remains available for comparison with earlier recall runs.
/// </summary>
internal static class RetrieveCommand
{
    public static async Task<int> RunAsync(
        CliContext context, ParsedCommandLine parsed, CancellationToken ct,
        Func<string, string?>? readEnvironment = null)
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

        var retrieval = baseline ? "bm25" : "lexical";
        IReadOnlyList<TranscriptWindow>[]? semantic = null;
        readEnvironment ??= Environment.GetEnvironmentVariable;
        if (!baseline && windows.Count > 0
            && readEnvironment("UINDOSILL_EXPERIMENTAL_EMBEDDING_MODEL") is { Length: > 0 } model)
        {
            // Build once per transcript. If anything fails, compare all questions against the
            // same lexical baseline. Never print a server log, path, or transcript on failure.
            try
            {
                await using var provider = await LlamaServerEmbeddingProvider.StartAsync(model,
                    readEnvironment("UINDOSILL_EXPERIMENTAL_EMBEDDING_SERVER"), ct).ConfigureAwait(false);
                var index = await SemanticWindowIndex.CreateAsync(provider, windows, ct).ConfigureAwait(false);
                semantic = new IReadOnlyList<TranscriptWindow>[questions.Count];
                for (var i = 0; i < questions.Count; i++)
                {
                    semantic[i] = await index.RetrieveAsync(questions[i], top, ct).ConfigureAwait(false);
                }
                retrieval = "hybrid";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                    or HttpRequestException or JsonException or ArgumentException or Win32Exception
                    or TimeoutException or OperationCanceledException or NotSupportedException)
            {
                semantic = null;
                retrieval = "lexical-fallback";
                context.WriteError($"Local embeddings unavailable ({ex.GetType().Name}). Using lexical retrieval.");
            }
        }

        // The emitted array remains in prompt order. Retain selection priority separately
        // so rank metrics do not mistake an early contextual neighbour for the best match.
        var results = new List<Result>();
        for (var i = 0; i < questions.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var question = questions[i];
            try
            {
                var hits = retriever is not null
                    ? retriever.Retrieve(question, top)
                        .Select((hit, rank) => new EvidenceHit(hit.Window, rank + 1, hit.Score)).ToArray()
                    : AskEvidenceSelector.SelectRanked(windows, question, top, semanticMatches: semantic?[i])
                        .Select((window, rank) => new EvidenceHit(window, rank + 1))
                        .OrderBy(hit => hit.Window.Start).ThenBy(hit => hit.Window.FirstSegment).ToArray();
                results.Add(new Result(question, hits, retrieval));
            }
            catch (InvalidOperationException ex)
            {
                context.WriteError(ex.Message);
                return ExitCodes.RuntimeError;
            }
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
        IReadOnlyList<Result> results)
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
            foreach (var (question, hits, retrieval) in results)
            {
                writer.WriteStartObject();
                writer.WriteString("question", question);
                writer.WriteString("retrieval", retrieval);
                writer.WriteStartArray("hits");
                for (var rank = 0; rank < hits.Count; rank++)
                {
                    var hit = hits[rank];
                    writer.WriteStartObject();
                    writer.WriteNumber("rank", rank + 1);
                    writer.WriteNumber("promptOrder", rank + 1);
                    writer.WriteNumber("relevanceRank", hit.RelevanceRank);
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
        IReadOnlyList<Result> results)
    {
        context.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{selection}: {segmentCount} segments in {windowCount} windows of ~{options.WindowLength.TotalSeconds:0} s at {options.Stride.TotalSeconds:0} s stride"));
        foreach (var (question, hits, retrieval) in results)
        {
            context.WriteLine();
            context.WriteLine($"? {question} ({retrieval})");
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
                    $"  {rank + 1,2}. (relevance {hit.RelevanceRank}) {hit.Window.CitationId,-12} [{Timecode.ToClock(hit.Window.Start)}–{Timecode.ToClock(hit.Window.End)}]{score}  {preview}"));
            }
        }
    }

    private sealed record Result(string Question, IReadOnlyList<EvidenceHit> Hits, string Retrieval);

    private sealed record EvidenceHit(TranscriptWindow Window, int RelevanceRank, double? Score = null);
}
