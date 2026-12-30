using Parakeet.Core.Formatting;
using Parakeet.Core.Transcription;

namespace Parakeet.Cli;

internal static class CliInputs
{
    public static TranscriptDocument ReadTranscript(CliContext context, string path)
    {
        try
        {
            var document = JsonTranscriptReader.Read(File.ReadAllText(path));
            if (document.RecordingWarning is { } warning)
            {
                context.WriteError($"WARNING: {warning}");
            }
            return document;
        }
        catch (FormatException ex)
        {
            throw new CliUsageException($"{path}: {ex.Message}", ex);
        }
    }

    public static bool TryResolveScoringReferences(
        CliContext context, ParsedCommandLine parsed, string referenceUsage, string hypothesisUsage,
        out string? referencePath, out string? referenceDirectory)
    {
        referencePath = parsed.Value("reference");
        referenceDirectory = parsed.Value("reference-dir");
        if (string.IsNullOrEmpty(referencePath) == string.IsNullOrEmpty(referenceDirectory))
        {
            context.WriteError(referenceUsage);
            return false;
        }

        if (referencePath is { Length: > 0 } && !File.Exists(referencePath))
        {
            context.WriteError($"Reference not found: {referencePath}");
            return false;
        }

        if (referenceDirectory is { Length: > 0 } && !Directory.Exists(referenceDirectory))
        {
            context.WriteError($"Reference directory not found: {referenceDirectory}");
            return false;
        }

        if (parsed.Positionals.Count == 0)
        {
            context.WriteError(hypothesisUsage);
            return false;
        }

        return FilesExist(context, parsed.Positionals, "Hypothesis not found: ");
    }

    public static bool TryResolveFileInputs(CliContext context, ParsedCommandLine parsed, string usage, out string? id)
    {
        id = null;
        if (parsed.Positionals.Count == 0)
        {
            context.WriteError(usage);
            return false;
        }

        id = parsed.Value("id");
        if (id is { Length: > 0 } && parsed.Positionals.Count > 1)
        {
            context.WriteError("--id names one output, so it takes one input file.");
            return false;
        }

        return FilesExist(context, parsed.Positionals, "File not found: ");
    }

    private static bool FilesExist(CliContext context, IReadOnlyList<string> paths, string missingFile)
    {
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                context.WriteError(missingFile + path);
                return false;
            }
        }

        return true;
    }
}
