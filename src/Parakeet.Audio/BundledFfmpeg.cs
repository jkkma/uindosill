namespace Parakeet.Audio;

/// <summary>Locates the same bundled executable for decoding and subtitle muxing.</summary>
public static class BundledFfmpeg
{
    public const string DirectoryEnvironmentVariable = "UINDOSILL_FFMPEG_DIR";

    public static string? Find(string baseDirectory)
    {
        if (Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable) is { Length: > 0 } directory)
        {
            var overridden = Path.GetFullPath("ffmpeg.exe", Path.GetFullPath(directory));
            if (File.Exists(overridden))
            {
                return overridden;
            }
        }

        var native = Path.GetFullPath(Path.Combine(baseDirectory, "native"));
        var vendored = Path.Combine(native, "win-x64", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(vendored))
        {
            return vendored;
        }

        var flat = Path.Combine(native, "ffmpeg", "ffmpeg.exe");
        return File.Exists(flat) ? flat : null;
    }
}
