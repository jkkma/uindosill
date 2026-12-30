using Parakeet.App.Services;
using Parakeet.Core.Formatting;
using Parakeet.Core.Jobs;
using static Parakeet.App.Tests.AppAudioFixtures;
using static Parakeet.App.Tests.TidyTests;

namespace Parakeet.App.Tests;

/// <summary>
/// A recording that is only partly there, in the window: the transcript of the rest is kept, and the
/// row and the summary both say that it is not the whole.
/// </summary>
public class DamagedRecordingTests
{
    [Fact]
    public async Task ExportingPartialAudioPreservesTheWarningInEveryVersion()
    {
        var (_, viewModel, directory) = TranscribeTestFixture.Create("uindosill-partial-exports", () => new FakeEngineProvider());
        var cut = WriteSpeechWav(directory, "cut.wav");
        using (var file = new FileStream(cut, FileMode.Open))
        {
            file.SetLength(file.Length - (2 * 16_000 * 2));
        }
        viewModel.AddFiles([cut]);
        viewModel.TidyUpTranscript = true;
        viewModel.LabelSpeakers = true;
        viewModel.SpokenLanguage = new("es");
        viewModel.TranslateToEnglish = true;
        Select(viewModel, "json", "md");
        await viewModel.StartCommand.ExecuteAsync(null);
        viewModel.SelectedJob = viewModel.Jobs[0];
        await viewModel.ExportFilesCommand.ExecuteAsync(null);
        const string warning = "Partial transcript. The file is incomplete: the last 2.0 s of its audio is missing.";
        foreach (var stem in new[] { "cut", "cut.en", "cut.tidy" })
        {
            var document = JsonTranscriptReader.Read(await File.ReadAllTextAsync(Path.Combine(directory, stem + ".json")));
            Assert.Equal(warning, document.RecordingWarning);
            Assert.Contains(warning, await File.ReadAllTextAsync(Path.Combine(directory, stem + ".md")), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ACutRecordingIsDoneWithoutPartOfItself()
    {
        var (_, viewModel, directory) = TranscribeTestFixture.Create("uindosill-damaged", () => new FakeEngineProvider());
        var cut = WriteSpeechWav(directory, "cut.wav");
        using (var file = new FileStream(cut, FileMode.Open))
        {
            // Four seconds by its header, two by its content.
            file.SetLength(file.Length - (2 * 16_000 * 2));
        }

        viewModel.AddFiles([cut, WriteSpeechWav(directory, "whole.wav")]);
        Select(viewModel, "txt");

        await viewModel.StartCommand.ExecuteAsync(null);

        var row = viewModel.Jobs[0];
        Assert.Equal(JobState.Completed, row.State);
        Assert.NotEmpty(row.Transcript);
        Assert.Contains("Done, without part of the recording", row.Status, StringComparison.Ordinal);
        Assert.Contains("The file is incomplete: the last 2.0 s of its audio is missing.", row.Warning, StringComparison.Ordinal);
        Assert.Contains("transcribed without part of the recording", viewModel.StatusMessage, StringComparison.Ordinal);

        var whole = viewModel.Jobs[1];
        Assert.Equal(JobState.Completed, whole.State);
        Assert.DoesNotContain("without", whole.Status, StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(whole.Warning));
    }
}
