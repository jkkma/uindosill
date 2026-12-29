namespace Parakeet.Tests;

internal static class TestPaths
{
    internal static string? FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Uindosill.slnx")))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}
