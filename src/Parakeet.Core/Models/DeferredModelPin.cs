namespace Parakeet.Core.Models;

/// <summary>
/// A file in the weights repository whose digest is recorded now so that a later version does not
/// have to re-derive it, and which this version deliberately cannot install.
/// </summary>
/// <remarks>
/// A pin records the filename, size and digest. To make it installable, establish its licence,
/// register the notice in Attributions.ById and add its descriptor to <c>models</c>.
/// </remarks>
public sealed record DeferredModelPin
{
    public required string Id { get; init; }

    public required string Family { get; init; }

    public required string FileName { get; init; }

    public required Uri Url { get; init; }

    /// <summary>Exact size from the repository listing, for comparison against a download.</summary>
    public required long SizeBytes { get; init; }

    /// <summary>The LFS object id, which for this repository is the SHA-256 of the blob.</summary>
    public required string Sha256 { get; init; }

    /// <summary>What a later version would use this for. Not a claim that it works.</summary>
    public required string Purpose { get; init; }
}
