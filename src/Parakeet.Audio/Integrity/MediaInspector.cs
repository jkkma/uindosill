namespace Parakeet.Audio.Integrity;

/// <summary>Reads a compressed file's structure with the inspector for its container.</summary>
internal static class MediaInspector
{
    /// <summary>Opens and inspects a file, or returns null when nothing can be said about it.</summary>
    /// <remarks>
    /// Never the reason a file fails: this is a second opinion on one the decoder reads for itself.
    /// </remarks>
    public static AudioInspection? TryInspect(
        string path, AudioContainer container, bool scanContent, TimeSpan? decoded = null, CancellationToken ct = default)
    {
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            return Inspect(stream, container, scanContent, decoded, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <param name="stream">The file. Read, and left open.</param>
    /// <param name="container">What the file's first bytes say it is.</param>
    /// <param name="scanContent">
    /// Whether to look at the audio itself as well as the index. The index is a few reads; the
    /// audio is the whole file, though without decoding any of it.
    /// </param>
    /// <param name="decoded">How much was decoded, which tells apart the audio tracks of a file with several.</param>
    /// <param name="ct">Stops the scan.</param>
    public static AudioInspection? Inspect(
        Stream stream, AudioContainer container, bool scanContent, TimeSpan? decoded = null, CancellationToken ct = default)
    {
        var file = new MediaBytes(stream);
        return container switch
        {
            AudioContainer.Mp4 => Mp4Inspector.Inspect(file, scanContent, decoded, ct),
            AudioContainer.Mp3 or AudioContainer.Aac => MpegAudioInspector.Inspect(file, scanContent, ct),
            AudioContainer.Asf => AsfInspector.Inspect(file, scanContent, ct),
            AudioContainer.Flac => FlacInspector.Inspect(file, scanContent, ct),
            AudioContainer.Matroska => MatroskaInspector.Inspect(file, scanContent, decoded, ct),
            _ => null,
        };
    }
}
