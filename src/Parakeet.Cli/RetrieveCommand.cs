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
        Func<string, string?>? readEnvironment = null,
        Func<string, string?, CancellationToken, Task<IEmbeddingProvider>>? startEmbeddingProvider = null)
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
        var tops = ParseTops(parsed.Values("top"), baseline ? 10 : AskEvidenceSelector.DefaultWindowCount, out var invalidTop);
        if (tops is null)
        {
            context.WriteError($"--top needs an integer between 1 and 1000, got '{invalidTop}'.");
            return ExitCodes.UsageError;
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

        var maxTop = tops.Max();
        var retrieval = baseline ? "bm25" : "lexical";
        IReadOnlyList<TranscriptWindow>[]? semantic = null;
        readEnvironment ??= Environment.GetEnvironmentVariable;
        if (!baseline && windows.Count > 0
            && readEnvironment("UINDOSILL_EXPERIMENTAL_EMBEDDING_MODEL") is { Length: > 0 } model)
        {
            // Build once per transcript and query up to maxTop once per question. Because
            // SemanticWindowIndex.RetrieveAsync ranks independently of limit and truncates at the
            // end, slicing each question's top-maxTop prefix reproduces per-depth retrieval while
            // avoiding repeated model startups and embedding passes. Never print a server log,
            // path, or transcript on failure.
            try
            {
                var server = readEnvironment("UINDOSILL_EXPERIMENTAL_EMBEDDING_SERVER");
                IEmbeddingProvider provider = startEmbeddingProvider is not null
                    ? await startEmbeddingProvider(model, server, ct).ConfigureAwait(false)
                    : await LlamaServerEmbeddingProvider.StartAsync(model, server, ct).ConfigureAwait(false);
                try
                {
                    var index = await SemanticWindowIndex.CreateAsync(provider, windows, ct).ConfigureAwait(false);
                    semantic = new IReadOnlyList<TranscriptWindow>[questions.Count];
                    for (var i = 0; i < questions.Count; i++)
                    {
                        semantic[i] = await index.RetrieveAsync(questions[i], maxTop, ct).ConfigureAwait(false);
                    }
                    retrieval = "hybrid";
                }
                finally
                {
                    if (provider is IAsyncDisposable asyncDisposable)
                    {
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    }
                    else if (provider is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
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

        // Evaluate each requested depth separately because TopicWindowSelector.SelectRanked uses
        // maxWindows for direct-anchor limits, contextual frontier expansion, and hybrid fusion.
        var depthResults = new List<DepthResult>(tops.Count);
        foreach (var top in tops)
        {
            var results = new List<Result>(questions.Count);
            for (var i = 0; i < questions.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var question = questions[i];
                IReadOnlyList<TranscriptWindow>? semanticForTop = null;
                if (semantic is not null)
                {
                    var matches = semantic[i];
                    semanticForTop = matches.Count <= top ? matches : matches.Take(top).ToArray();
                }

                try
                {
                    var hits = retriever is not null
                        ? retriever.Retrieve(question, top)
                            .Select((hit, rank) => new EvidenceHit(hit.Window, rank + 1, hit.Score)).ToArray()
                        : AskEvidenceSelector.SelectRanked(windows, question, top, semanticMatches: semanticForTop)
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

            depthResults.Add(new DepthResult(top, results));
        }

        if (parsed.HasFlag("json"))
        {
            WriteJson(context, transcriptPath, document.Segments.Count, windows.Count, options, selection, depthResults);
        }
        else
        {
            WriteText(context, document.Segments.Count, windows.Count, options, selection, depthResults);
        }

        return ExitCodes.Success;
    }

    private static List<int>? ParseTops(IReadOnlyList<string> rawValues, int defaultTop, out string? invalid)
    {
        invalid = null;
        if (rawValues.Count == 0)
        {
            return [defaultTop];
        }

        var tops = new List<int>();
        var seen = new HashSet<int>();
        foreach (var raw in rawValues)
        {
            foreach (var part in raw.Split(',', StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    || parsed < 1 || parsed > 1000)
                {
                    invalid = part;
                    return null;
                }

                if (seen.Add(parsed))
                {
                    tops.Add(parsed);
                }
            }
        }

        return tops;
    }

    private static void WriteJson(
        CliContext context,
        string transcriptPath,
        int segmentCount,
        int windowCount,
        TranscriptWindowOptions options,
        string selection,
        IReadOnlyList<DepthResult> depthResults)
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
            if (depthResults.Count == 1)
            {
                writer.WriteNumber("top", depthResults[0].Top);
                WriteResultsArray(writer, depthResults[0].Results);
            }
            else
            {
                writer.WriteStartArray("tops");
                foreach (var depth in depthResults)
                {
                    writer.WriteNumberValue(depth.Top);
                }
                writer.WriteEndArray();

                writer.WriteStartArray("depths");
                foreach (var depth in depthResults)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("top", depth.Top);
                    WriteResultsArray(writer, depth.Results);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        context.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static void WriteResultsArray(Utf8JsonWriter writer, IReadOnlyList<Result> results)
    {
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
    }

    private static void WriteText(
        CliContext context,
        int segmentCount,
        int windowCount,
        TranscriptWindowOptions options,
        string selection,
        IReadOnlyList<DepthResult> depthResults)
    {
        context.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{selection}: {segmentCount} segments in {windowCount} windows of ~{options.WindowLength.TotalSeconds:0} s at {options.Stride.TotalSeconds:0} s stride"));
        foreach (var (top, results) in depthResults)
        {
            if (depthResults.Count > 1)
            {
                context.WriteLine();
                context.WriteLine(string.Create(CultureInfo.InvariantCulture, $"top {top}:"));
            }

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
    }

    private sealed record DepthResult(int Top, IReadOnlyList<Result> Results);

    private sealed record Result(string Question, IReadOnlyList<EvidenceHit> Hits, string Retrieval);

    private sealed record EvidenceHit(TranscriptWindow Window, int RelevanceRank, double? Score = null);
}
