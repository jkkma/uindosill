using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Parakeet.App.Services;
using Parakeet.Core.Models;
using Parakeet.Engine.Python;
using Choice = Parakeet.App.Services.UninstallCleanup.Choice;

namespace Parakeet.App.Tests;

public class UninstallCleanupTests
{
    internal static string DataRoot() => Path.Combine(TestTemp.NewDirectory("uninstall"), UserDataPaths.DirectoryName);

    internal static string Write(string root, string relative, string contents)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    internal static UninstallCleanup.DownloadPin Pin(string relative, string contents)
    {
        var bytes = Encoding.UTF8.GetBytes(contents);
        return new(relative, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal static UninstallCleanup.Plan Inspect(string root, params UninstallCleanup.DownloadPin[] pins) =>
        Assert.IsType<UninstallCleanup.Plan>(UninstallCleanup.Inspect(root, root + "Desktop", pins));

    [Fact]
    public void InvalidCudaMetadataDoesNotSuppressSettingsCleanup()
    {
        var root = DataRoot();
        var settings = Write(root, "settings.json", """{"checkForUpdatesOnLaunch":false}""");
        var pins = UninstallCleanup.DownloadPins(() => CudaPackManifest.Parse("null"));

        var plan = Assert.IsType<UninstallCleanup.Plan>(UninstallCleanup.Inspect(root, root + "Desktop", pins));

        Assert.True(plan.Apply(Choice.Preferences));
        Assert.False(File.Exists(settings));
    }

    [Fact]
    public void OnlyCompleteMatchingDownloadsAreRemoved()
    {
        var root = DataRoot();
        var known = Write(root, "models/known/model.gguf", "verified");
        var altered = Write(root, "models/known/altered.gguf", "different");
        var manual = Write(root, "models/known/manual.gguf", "verified");
        var partial = Write(root, "models/known/model.gguf.part", "partial");
        var settings = Write(root, "settings.json", "{\"backend\":\"cpu\"}");

        var plan = Inspect(root, Pin("models/known/model.gguf", "verified"), Pin("models/known/altered.gguf", "published"));
        Assert.Equal(2, plan.Downloads.Count);
        Assert.False(plan.Apply(Choice.Downloads));
        Assert.False(File.Exists(known));
        Assert.All(new[] { altered, manual, partial, settings }, path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData((int)Choice.Keep, true, true)]
    [InlineData((int)Choice.Preferences, false, true)]
    [InlineData((int)Choice.Token, true, false)]
    [InlineData((int)(Choice.Preferences | Choice.Token), false, false)]
    public void PreferencesAndTokenAreIndependentInBothSettingsCopies(int choices, bool preferences, bool token)
    {
        var root = DataRoot();
        const string contents = """{"futurePreference":{"name":"arbitrary"},"huggingFaceToken":"hf_fixture"}""";
        var current = Write(root, "settings.json", contents);
        var staged = Write(root, "settings.json.tmp", contents);
        var unknown = Write(root, "settings-backup.json", contents);

        Assert.True(Inspect(root).Apply((Choice)choices));
        Assert.Equal(contents, File.ReadAllText(unknown));
        foreach (var path in new[] { current, staged })
        {
            if (!preferences && !token)
            {
                Assert.False(File.Exists(path));
                continue;
            }

            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(token, json.RootElement.TryGetProperty("huggingFaceToken", out var value));
            if (token)
            {
                Assert.Equal("hf_fixture", value.GetString());
            }

            Assert.Equal(preferences, json.RootElement.TryGetProperty("futurePreference", out value));
            if (preferences)
            {
                Assert.Equal("arbitrary", value.GetProperty("name").GetString());
            }
        }
    }

    [Fact]
    public void UnknownPathsAndAnOverlappingInstallationAreRefused()
    {
        var root = DataRoot();
        var outside = Write(Path.GetDirectoryName(root)!, "Documents/owned.gguf", "verified");
        var manual = Write(root, "models/manual.gguf", "verified");
        var settings = Write(root, "settings.json", "{}");
        var pathPins = new[] {
            Pin(outside, "verified"), Pin("../Documents/owned.gguf", "verified"), Pin("models/../models/manual.gguf", "verified"),
            Pin("settings.json", "{}"),
        };

        Assert.Empty(Inspect(root, pathPins).Downloads);
        Assert.Null(UninstallCleanup.Inspect(Path.GetDirectoryName(outside)!, root + "Desktop", pathPins));
        Assert.Null(UninstallCleanup.Inspect(root, Path.Combine(root, "install"), pathPins));
        Assert.Null(UninstallCleanup.Inspect(root, Path.GetDirectoryName(root)!, pathPins));
        Assert.True(File.Exists(manual));
        Assert.True(File.Exists(settings));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void MissingAndChangedFilesStayOutsideTheRequestedCleanup()
    {
        var root = DataRoot();
        Assert.Null(UninstallCleanup.Inspect(root, root + "Desktop", []));
        Assert.False(Directory.Exists(root));

        var file = Write(root, "settings.json", "{\"backend\":\"cpu\"}");
        var plan = Inspect(root);
        File.WriteAllText(file, "{\"backend\":\"vulkan\"}");
        Assert.False(plan.Apply(Choice.Preferences));
        Assert.Contains("vulkan", File.ReadAllText(file), StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadableSettingsRequireBothChoices()
    {
        var root = DataRoot();
        var file = Write(root, "settings.json", "truncated JSON");
        var plan = Inspect(root);
        Assert.False(plan.Apply(Choice.Token));
        Assert.False(plan.Apply(Choice.Preferences));
        Assert.Equal("truncated JSON", File.ReadAllText(file));
        Assert.True(plan.Apply(Choice.Preferences | Choice.Token));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void AFileLockedOnWindowsStrandsOnlyItself()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete an open file.");

        var root = DataRoot();
        var settings = Write(root, "settings.json", "{\"backend\":\"cpu\"}");
        var weights = Write(root, "models/known.gguf", "verified");
        var plan = Inspect(root, Pin("models/known.gguf", "verified"));
        using (new FileStream(settings, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(plan.Apply(Choice.Downloads | Choice.Preferences));
        }

        Assert.True(File.Exists(settings));
        Assert.False(File.Exists(weights));
    }

    [Fact]
    public void LinkedFilesAndAncestorsAreNotTraversedOrUnlinked()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links on Windows requires privilege.");

        var root = DataRoot();
        var other = TestTemp.NewDirectory("uninstall-linked");
        var weights = Write(other, "known.gguf", "verified");
        var settings = Write(other, "settings.json", "{}");
        Directory.CreateDirectory(root);
        var link = Directory.CreateSymbolicLink(Path.Combine(root, "models"), other);
        var settingsLink = File.CreateSymbolicLink(Path.Combine(root, "settings.json"), settings);
        var plan = Inspect(root, Pin("models/known.gguf", "verified"));
        Assert.Empty(plan.Downloads);
        Assert.Empty(plan.Settings);

        var profile = TestTemp.NewDirectory("profile");
        var realProfile = TestTemp.NewDirectory("profile-target");
        Directory.CreateDirectory(Path.Combine(realProfile, UserDataPaths.DirectoryName));
        var aliasedProfile = Directory.CreateSymbolicLink(Path.Combine(profile, "alias"), realProfile);
        var aliasedRoot = Path.Combine(aliasedProfile.FullName, UserDataPaths.DirectoryName);
        Assert.Null(UninstallCleanup.Inspect(aliasedRoot, root + "Desktop", []));
        Assert.True(link.Exists);
        Assert.True(settingsLink.Exists);
        Assert.True(File.Exists(weights));
        Assert.True(File.Exists(settings));
    }

    [Fact]
    public void WindowsJunctionsAreNotTraversedOrUnlinked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Creating a junction requires Windows.");

        var root = DataRoot();
        var outside = TestTemp.NewDirectory("uninstall-junction");
        var weights = Write(outside, "known.gguf", "verified");
        Directory.CreateDirectory(root);
        var link = Path.Combine(root, "models");

        // A junction, unlike a Windows symbolic link, requires neither Developer Mode nor elevation.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var token in new[] { "/d", "/c", "mklink", "/J", link, outside })
        {
            start.ArgumentList.Add(token);
        }

        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(10_000));
        Assert.Equal(0, process.ExitCode);

        Assert.Empty(Inspect(root, Pin("models/known.gguf", "verified")).Downloads);
        Assert.True(Directory.Exists(link));
        Assert.True(File.Exists(weights));
    }
}
