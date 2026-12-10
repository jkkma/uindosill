using Parakeet.Core.Models;

namespace Parakeet.App.Services;

/// <summary>Removes the canonical user data directory with explicit consent during uninstall.</summary>
public static class UninstallCleanup
{
    internal static void Run(string installRoot)
    {
        try
        {
            var root = UserDataPaths.DefaultRootDirectory();
            if (ResolvedTarget(root, installRoot) is not null && UninstallPrompt.Ask(root) == UninstallChoice.Delete)
            {
                DeleteUserData(root, installRoot);
            }
        }
        catch
        {
            // An unavailable prompt or data directory should not prevent uninstall.
        }
    }

    /// <summary>The approved data directory, if it exists and leaves the installation intact.</summary>
    internal static DirectoryInfo? ResolvedTarget(string userDataRoot, string installRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userDataRoot));
        if (!string.Equals(Path.GetFileName(root), UserDataPaths.DirectoryName, StringComparison.Ordinal))
        {
            return null;
        }

        var directory = new DirectoryInfo(root);
        if (!directory.Exists)
        {
            return null;
        }

        var install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        return IsUnderOrEqual(install, root) ? null : directory;
    }

    /// <summary>Deletes the approved data directory without traversing reparse points.</summary>
    public static void DeleteUserData(string userDataRoot, string installRoot)
    {
        try
        {
            var directory = ResolvedTarget(userDataRoot, installRoot);
            if (directory is null)
            {
                return;
            }

            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                directory.Delete();
                return;
            }

            DeleteWhatCanBe(directory);
        }
        catch
        {
            // Nothing under this directory is worth failing an uninstall over.
        }
    }

    private static void DeleteWhatCanBe(DirectoryInfo directory)
    {
        try
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                try
                {
                    var attributes = entry.Attributes;
                    var isLink = (attributes & FileAttributes.ReparsePoint) != 0;
                    if (entry is DirectoryInfo child && !isLink)
                    {
                        DeleteWhatCanBe(child);
                        continue;
                    }

                    if (!isLink && (attributes & FileAttributes.ReadOnly) != 0)
                    {
                        entry.Attributes = attributes & ~FileAttributes.ReadOnly;
                    }

                    entry.Delete();
                }
                catch
                {
                    // A locked or inaccessible entry should leave its siblings removable.
                }
            }
        }
        catch
        {
            // The directory could not be enumerated.
        }

        try
        {
            directory.Delete();
        }
        catch
        {
            // The directory still contains files or cannot be removed.
        }
    }

    private static bool IsUnderOrEqual(string candidate, string ancestor)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(candidate, ancestor, comparison)
            || candidate.StartsWith(ancestor + Path.DirectorySeparatorChar, comparison);
    }
}
