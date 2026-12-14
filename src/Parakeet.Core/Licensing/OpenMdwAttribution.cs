namespace Parakeet.Core.Licensing;

/// <summary>OpenMDW 1.1 requires the agreement and applicable source notices with redistributed materials.</summary>
internal sealed record OpenMdwAttribution : IModelAttribution
{
    public required string Title { get; init; }
    public required Uri Source { get; init; }
    public required Uri Conversion { get; init; }
    public required string LicencePath { get; init; }
    public required string NoticePath { get; init; }

    public string ToPlainText(string newLine = "\n") => string.Join(newLine,
        Title + " by NVIDIA Corporation",
        Source.ToString(),
        "Converted to GGUF and quantised by handy-computer.",
        Conversion.ToString(),
        $"OpenMDW License Agreement 1.1. A copy ships at {LicencePath}.",
        $"The original notices ship at {NoticePath}.");
}
