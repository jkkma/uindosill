using Parakeet.App.Services;
using Choice = Parakeet.App.Services.UninstallCleanup.Choice;
using static Parakeet.App.Tests.UninstallCleanupTests;

namespace Parakeet.App.Tests;

public class UninstallPromptTests
{
    [Fact]
    public void UnknownLargeModelsDoNotTriggerTheDownloadsQuestion()
    {
        var root = DataRoot();
        var model = Write(root, "models/manual.gguf", "");
        using (var file = File.OpenWrite(model))
        {
            file.SetLength(64L * 1024 * 1024 + 1);
        }

        Assert.Equal(Choice.Keep, Inspect(root).Ask((_, _) => throw new InvalidOperationException("Unexpected prompt")));
    }

    [Fact]
    public void SmallSettingsAndAStoredTokenTriggerSeparateChoices()
    {
        var root = DataRoot();
        Write(root, "settings.json", """{"backend":"cpu","huggingFaceToken":"hf_fixture"}""");
        var prompts = new List<string>();
        var choices = Inspect(root).Ask((caption, message) =>
        {
            prompts.Add(caption);
            Assert.Contains(root, message, StringComparison.Ordinal);
            Assert.DoesNotContain("hf_fixture", message, StringComparison.Ordinal);
            Assert.Contains("Choose No", message, StringComparison.Ordinal);
            return caption.Contains("token", StringComparison.OrdinalIgnoreCase);
        });

        Assert.Equal(Choice.Token, choices);
        Assert.Collection(prompts,
            caption => Assert.Contains("preferences", caption, StringComparison.OrdinalIgnoreCase),
            caption => Assert.Contains("token", caption, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void KnownDownloadsCanBeKeptIndependentlyOfPreferences()
    {
        var root = DataRoot();
        var weights = Write(root, "models/known.gguf", "verified");
        var settings = Write(root, "settings.json", "{\"backend\":\"cpu\"}");
        var plan = Inspect(root, Pin("models/known.gguf", "verified"));
        var downloadsPrompts = 0;
        var choices = plan.Ask((caption, message) =>
        {
            if (caption.Contains("downloads", StringComparison.Ordinal))
            {
                downloadsPrompts++;
                Assert.Contains(root, message, StringComparison.Ordinal);
                Assert.Contains("8 B", message, StringComparison.Ordinal);
                Assert.Contains("command-line tool", message, StringComparison.Ordinal);
                Assert.Contains("matching files", message, StringComparison.Ordinal);
            }

            return caption.Contains("preferences", StringComparison.OrdinalIgnoreCase);
        });

        Assert.Equal(1, downloadsPrompts);
        Assert.Equal(Choice.Preferences, choices);
        Assert.True(plan.Apply(choices));
        Assert.True(File.Exists(weights));
        Assert.False(File.Exists(settings));
    }

    [Fact]
    public void DecliningAllQuestionsKeepsEverything()
    {
        var root = DataRoot();
        var downloads = Write(root, "models/known.gguf", "verified");
        var settings = Write(root, "settings.json", """{"backend":"cpu","huggingFaceToken":"hf_fixture"}""");
        var plan = Inspect(root, Pin("models/known.gguf", "verified"));

        Assert.True(plan.Apply(plan.Ask((_, _) => false)));
        Assert.True(File.Exists(downloads));
        Assert.Contains("hf_fixture", File.ReadAllText(settings), StringComparison.Ordinal);
    }
}
