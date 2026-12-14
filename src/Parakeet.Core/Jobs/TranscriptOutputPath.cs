namespace Parakeet.Core.Jobs;

/// <summary>Compares destinations and protects the files an input path refers to.</summary>
public static class TranscriptOutputPath
{
    public static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Resolves the destination directory's links. An atomic write replaces a file link itself.</summary>
    public static string ForWrite(string path)
    {
        var full = NormaliseWindowsPath(Path.GetFullPath(path));
        var directory = Path.GetDirectoryName(full);
        return directory is null ? full : Path.Combine(ResolveDirectory(new DirectoryInfo(directory)), Path.GetFileName(full));
    }

    /// <summary>Both the name a caller supplied and its target need to survive a write.</summary>
    public static IEnumerable<string> ForRead(string path)
    {
        var entry = ForWrite(path);
        yield return entry;

        if (TryResolveLink(new FileInfo(entry)) is { } target)
        {
            yield return ForWrite(target.FullName);
        }
    }

    private static string ResolveDirectory(DirectoryInfo directory)
    {
        if (directory.Parent is not { } parent)
        {
            return directory.FullName;
        }

        var resolved = new DirectoryInfo(Path.Combine(ResolveDirectory(parent), directory.Name));
        return TryResolveLink(resolved) is { } target
            ? NormaliseWindowsPath(target.FullName)
            : resolved.FullName;
    }

    private static FileSystemInfo? TryResolveLink(FileSystemInfo path)
    {
        try
        {
            return path.LinkTarget is null ? null : path.ResolveLinkTarget(returnFinalTarget: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A broken, unreadable or cyclic link still reserves its own name. Let the ordinary
            // file handling report the failed input or destination when it is actually opened.
            return null;
        }
    }

    private static string NormaliseWindowsPath(string full)
    {
        if (!OperatingSystem.IsWindows()
            || !(full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)))
        {
            return full;
        }

        // The extended and ordinary names still address the same directory entry. Compare
        // the UNC and drive-letter forms consistently, while leaving other device names alone.
        if (full.AsSpan(4).StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + full[8..];
        }

        return full.Length >= 7 && char.IsAsciiLetter(full[4]) && full[5] == ':' && full[6] == '\\'
            ? full[4..]
            : full;
    }
}
