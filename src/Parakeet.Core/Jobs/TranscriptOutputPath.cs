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

        var resolved = ResolveLink(new FileInfo(entry), resolvingLinks: null);
        if (!Comparer.Equals(entry, resolved))
        {
            yield return resolved;
        }
    }

    private static string ResolveDirectory(DirectoryInfo directory, HashSet<string>? resolvingLinks = null)
    {
        if (directory.Parent is not { } parent)
        {
            return directory.FullName;
        }

        var resolved = new DirectoryInfo(Path.Combine(ResolveDirectory(parent, resolvingLinks), directory.Name));
        return ResolveLink(resolved, resolvingLinks);
    }

    private static string ResolveLink(FileSystemInfo entry, HashSet<string>? resolvingLinks)
    {
        string? target;
        try
        {
            var link = entry.LinkTarget;
            target = link is not null && OperatingSystem.IsWindows()
                ? entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                : link;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Leave unreadable and cyclic links for ordinary file handling to report.
            return entry.FullName;
        }

        if (target is null)
        {
            return entry.FullName;
        }

        resolvingLinks ??= new HashSet<string>(Comparer);
        if (!resolvingLinks.Add(entry.FullName))
        {
            return entry.FullName;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                // The final link target can still have symlinks in its parent directories.
                return entry is DirectoryInfo
                    ? ResolveDirectory(new DirectoryInfo(NormaliseWindowsPath(target)), resolvingLinks)
                    : ForWrite(target);
            }

            // A relative target is interpreted from the link's physical directory. Resolve each
            // component before applying '..' so it follows the same directory traversal as the OS.
            var resolved = target.StartsWith('/') ? "/" : Path.GetDirectoryName(entry.FullName)!;
            foreach (var part in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                resolved = part switch
                {
                    "." => resolved,
                    ".." => Path.GetDirectoryName(resolved) ?? resolved,
                    _ => ResolveLink(new FileInfo(Path.Combine(resolved, part)), resolvingLinks),
                };
            }

            return resolved;
        }
        finally
        {
            resolvingLinks.Remove(entry.FullName);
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
