namespace Parakeet.Engine.Python.Tests;

public sealed class InstallerStagingTests
{
    [Theory]
    [InlineData(PythonRuntime.BundleDirectoryName)]
    [InlineData(PythonRuntime.CudaPackDirectoryName)]
    public void OnlyAFinishedOwnersPartialExtractionCanBeReclaimed(string package)
    {
        var root = TestTemp.NewDirectory("uindosill-staging");
        var unrelated = Directory.CreateDirectory(Path.Combine(root, $".uindosill-{package}.staging-{Guid.NewGuid():N}"));
        var keep = Path.Combine(unrelated.FullName, "keep");
        File.WriteAllText(keep, "mine");

        string partial;
        using (PythonBundleInstaller.AcquireStaging(root, package, out partial))
        {
            Directory.CreateDirectory(partial);
            var file = Path.Combine(partial, "in-progress");
            File.WriteAllText(file, "active");
            Assert.ThrowsAny<IOException>(() => PythonBundleInstaller.AcquireStaging(root, package, out _));
            Assert.Equal("active", File.ReadAllText(file));
        }

        // A process exit releases the OS handle without running the installer's cleanup.
        using var retry = PythonBundleInstaller.AcquireStaging(root, package, out var fresh);
        Assert.False(Directory.Exists(partial));
        Assert.False(Directory.Exists(fresh));
        Assert.Equal("mine", File.ReadAllText(keep));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnownedDirectoriesSurviveAMissingOrMalformedMarker(bool malformed)
    {
        const string package = PythonRuntime.BundleDirectoryName;
        var root = TestTemp.NewDirectory("uindosill-staging");
        string path;
        string marker;
        using (var first = PythonBundleInstaller.AcquireStaging(root, package, out path))
        {
            marker = first.Name;
            Directory.CreateDirectory(path);
        }

        var keep = Path.Combine(path, "keep");
        File.WriteAllText(keep, "mine");
        if (malformed)
        {
            var invalid = Path.GetFileName(path)[..^32] + "../" + new string('a', 29);
            File.WriteAllText(marker, invalid);
            Assert.ThrowsAny<IOException>(() => PythonBundleInstaller.AcquireStaging(root, package, out _));
            Assert.Equal(invalid, File.ReadAllText(marker));
        }
        else
        {
            File.Delete(marker);
            using var next = PythonBundleInstaller.AcquireStaging(root, package, out var fresh);
            Assert.NotEqual(path, fresh);
        }

        Assert.Equal("mine", File.ReadAllText(keep));
    }
}
