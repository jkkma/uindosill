using Parakeet.App.Services;
using Parakeet.Core.Models;

namespace Parakeet.App.Tests;

/// <summary>The desktop installation's identity, layout, and separation from user data.</summary>
public class PackagingIdentityTests
{
    [Fact]
    public void ThePackageIdIsNotTheNameOfTheDataDirectory()
    {
        var dataDirectoryName = Path.GetFileName(UserDataPaths.DefaultRootDirectory());

        Assert.False(
            string.Equals(PackagingIdentity.PackageId, dataDirectoryName, StringComparison.OrdinalIgnoreCase),
            $"The installer package ID '{PackagingIdentity.PackageId}' matches the data directory name.");
    }

    [Fact]
    public void ThePackageIdIsASingleDirectoryName()
    {
        // A separator, a drive or a traversal in the id would put the install root somewhere other
        // than the directory this file reasons about, and every claim below with it.
        var id = PackagingIdentity.PackageId;

        Assert.NotEmpty(id);
        Assert.Equal(id, Path.GetFileName(id));
        Assert.DoesNotContain("..", id, StringComparison.Ordinal);
        Assert.False(Path.IsPathRooted(id));
    }

    [Fact]
    public void TheInstallRootAndTheDataRootAreDisjointDirectories()
    {
        var install = Normalise(PackagingIdentity.InstallRootDirectory());
        var data = Normalise(UserDataPaths.DefaultRootDirectory());
        var models = Normalise(Path.Combine(data, "models"));

        Assert.False(IsUnderOrEqual(data, install), $"'{data}' is inside the install root '{install}'.");
        Assert.False(IsUnderOrEqual(models, install), $"'{models}' is inside the install root '{install}'.");

        // The other direction matters too: an install root inside the data directory would be
        // wiped by anything this product ever does to its own data folder.
        Assert.False(IsUnderOrEqual(install, data), $"The install root '{install}' is inside '{data}'.");
    }

    [Fact]
    public void ARecursiveDeleteOfTheInstallRootLeavesTheModelsWhereTheyAre()
    {
        // Use the same relative directories as an installed copy under a temporary profile root.
        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        Assert.False(
            string.IsNullOrEmpty(localAppData),
            "This profile has no local application data directory, so neither path under test is the "
            + "one that ships. Nothing here is proven on such a machine.");

        var installRelative = Path.GetRelativePath(localAppData, PackagingIdentity.InstallRootDirectory());
        var modelsRelative = Path.GetRelativePath(
            localAppData, Path.Combine(UserDataPaths.DefaultRootDirectory(), "models"));

        var root = Normalise(TestTemp.NewDirectory("uindosill-uninstall-tests"));
        try
        {
            var install = Normalise(Path.Combine(root, installRelative));
            var models = Normalise(Path.Combine(root, modelsRelative));
            Assert.True(IsUnderOrEqual(install, root) && !IsUnderOrEqual(root, install), $"Install escapes the fixture: {install}");
            Assert.True(IsUnderOrEqual(models, root) && !IsUnderOrEqual(root, models), $"Models escape the fixture: {models}");

            Directory.CreateDirectory(Path.Combine(install, "native", "win-x64", "cpu"));
            File.WriteAllText(Path.Combine(install, "unins000.exe"), "stub");
            File.WriteAllText(Path.Combine(install, "unins000.dat"), "stub");
            File.WriteAllText(Path.Combine(install, "Uindosill.exe"), "stub");

            Directory.CreateDirectory(models);
            var weights = Path.Combine(models, "parakeet-tdt-0.6b-v3-f16.gguf");
            File.WriteAllText(weights, "1.34 GiB of somebody's afternoon");

            Directory.Delete(install, recursive: true);

            Assert.False(Directory.Exists(install));
            Assert.True(File.Exists(weights), "Removing the installation directory took the weights with it.");
            Assert.Equal("1.34 GiB of somebody's afternoon", File.ReadAllText(weights));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("win", true)]
    [InlineData("win-cuda", true)]
    [InlineData("win-arm64", false)]
    [InlineData(null, false)]
    public void TheRunningImageAndInstallerFilesEstablishTheChannel(string? channel, bool expected)
    {
        var directory = TestTemp.NewDirectory("uindosill-redirected-install");
        var executable = Path.Combine(directory, "Uindosill.exe");
        File.WriteAllText(executable, "stub");
        File.WriteAllText(Path.Combine(directory, "unins003.exe"), "stub");
        if (channel is not null)
        {
            File.WriteAllText(Path.Combine(directory, "install-channel.txt"), $"{channel}\r\n");
        }

        Assert.Null(PackagingIdentity.FindInstallation(directory, directory, executable));
        File.WriteAllText(Path.Combine(directory, "unins003.dat"), "stub");
        Assert.Null(PackagingIdentity.FindInstallation(directory, directory, Path.Combine(directory, "dotnet.exe")));
        Assert.Null(PackagingIdentity.FindInstallation(Path.Combine(directory, "elsewhere"), directory, executable));
        var installation = PackagingIdentity.FindInstallation(directory, directory, executable);
        Assert.Equal(expected, installation is not null);
        if (expected)
        {
            Assert.Equal(directory, installation!.RootDirectory);
            Assert.Equal(channel, installation.Channel);
            Assert.True(installation.NeedsRepair);
        }
    }

    [Fact]
    public void ACompleteInstallationWithValidManifestNeedsNoRepair()
    {
        var directory = CreateInstalledCopy("win", out var executable);

        var installation = PackagingIdentity.FindInstallation(
            directory, directory, executable, isSetupRunning: () => false);

        Assert.NotNull(installation);
        Assert.False(installation!.NeedsRepair);
        Assert.Null(installation.RepairReason);
    }

    [Fact]
    public void APendingInventoryMarksRepairNeededOnlyWhenSetupIsNotRunning()
    {
        var directory = CreateInstalledCopy("win", out var executable);
        File.WriteAllText(Path.Combine(directory, PackagingIdentity.PendingInventoryFile), "Uindosill.exe\r\n");

        var interrupted = PackagingIdentity.FindInstallation(
            directory, directory, executable, isSetupRunning: () => false);
        Assert.NotNull(interrupted);
        Assert.True(interrupted!.NeedsRepair);
        Assert.Contains("did not finish", interrupted.RepairReason, StringComparison.OrdinalIgnoreCase);

        var whileSetupRuns = PackagingIdentity.FindInstallation(
            directory, directory, executable, isSetupRunning: () => true);
        Assert.NotNull(whileSetupRuns);
        Assert.False(whileSetupRuns!.NeedsRepair);
    }

    [Fact]
    public void MissingPayloadFilesAndInvalidManifestEntriesMarkRepairNeeded()
    {
        var directory = CreateInstalledCopy("win-cuda", out var executable);
        var nativeDll = Path.Combine(directory, "native", "win-x64", "cohere.dll");
        File.Delete(nativeDll);

        var missing = PackagingIdentity.FindInstallation(
            directory, directory, executable, isSetupRunning: () => false);
        Assert.NotNull(missing);
        Assert.True(missing!.NeedsRepair);
        Assert.Contains("missing", missing.RepairReason, StringComparison.OrdinalIgnoreCase);

        // Restore the missing file, then corrupt the manifest with a traversal entry.
        Directory.CreateDirectory(Path.GetDirectoryName(nativeDll)!);
        File.WriteAllText(nativeDll, "stub");
        File.WriteAllText(
            Path.Combine(directory, PackagingIdentity.PayloadInventoryFile),
            "Uindosill.exe\r\ninstall-channel.txt\r\n..\\outside.dll\r\n");

        var invalid = PackagingIdentity.FindInstallation(
            directory, directory, executable, isSetupRunning: () => false);
        Assert.NotNull(invalid);
        Assert.True(invalid!.NeedsRepair);
        Assert.Contains("manifest", invalid.RepairReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackagingVersionReadsAssemblyMetadata()
    {
        Assert.NotNull(ReleaseVersion.Parse(PackagingIdentity.Version));
    }

    private static string CreateInstalledCopy(string channel, out string executable) =>
        CreateInstalledCopy("uindosill-health", channel, out executable,
            "install-files.txt", @"native\win-x64\cohere.dll");

    internal static string CreateInstalledCopy(
        string prefix, string channel, out string executable, params string[] additionalInventoryEntries)
    {
        var directory = TestTemp.NewDirectory(prefix);
        executable = Path.Combine(directory, "Uindosill.exe");
        File.WriteAllText(executable, "stub");
        File.WriteAllText(Path.Combine(directory, "install-channel.txt"), $"{channel}\r\n");
        File.WriteAllText(Path.Combine(directory, "unins000.exe"), "stub");
        File.WriteAllText(Path.Combine(directory, "unins000.dat"), "stub");

        const string inventoryFile = "install-files.txt";
        foreach (var entry in additionalInventoryEntries.Where(entry => entry != inventoryFile))
        {
            var path = Path.Combine(directory, entry.Replace('\\', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "stub");
        }

        File.WriteAllText(
            Path.Combine(directory, inventoryFile),
            string.Join("\r\n", ["Uindosill.exe", "install-channel.txt", .. additionalInventoryEntries]) + "\r\n");
        return directory;
    }

    [Fact]
    public void ThePackageIdSurvivesTheNormalisationsAnInstallerMightApply()
    {
        // The id reaches a directory name through a chain nobody here controls. Case folding and
        // stripping punctuation are the two plausible transforms; either one landing on the data
        // directory's name would be the same disaster arriving quietly.
        var dataDirectoryName = Path.GetFileName(UserDataPaths.DefaultRootDirectory());

        foreach (var candidate in new[]
        {
            PackagingIdentity.PackageId,
            new string(PackagingIdentity.PackageId.Where(char.IsLetterOrDigit).ToArray()),
        })
        {
            Assert.False(
                string.Equals(candidate, dataDirectoryName, StringComparison.OrdinalIgnoreCase),
                $"'{PackagingIdentity.PackageId}' normalises to '{candidate}', which is the data directory.");
        }
    }

    private static string Normalise(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsUnderOrEqual(string candidate, string ancestor)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(candidate, ancestor, comparison)
            || candidate.StartsWith(ancestor + Path.DirectorySeparatorChar, comparison);
    }
}
