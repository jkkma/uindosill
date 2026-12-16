using Parakeet.App.ViewModels;
using Parakeet.Core.Answers;
using Parakeet.Core.Jobs;
using Parakeet.Core.Retrieval;
using Parakeet.Core.Transcription;

namespace Parakeet.App.Tests;

public partial class AskChatTests
{
    [Theory]
    [InlineData("They said «returns fell by +5%» [S1]", "returns fell by −5%")]
    [InlineData("They said 'returns fell by +5%' [S1]", "returns fell by −5%")]
    [InlineData("At 45:05 they described falling returns. [S1]", "returns fell by −5%")]
    [InlineData("They described falling returns. [S1] [S2–S3]", "returns fell by −5%")]
    public async Task UnverifiedClaimsStayOutOfTheNextAsk(string reply, string source)
    {
        var transcript = GroundingTranscript(source);
        var provider = new SectionAnswerProvider((_, _, _) => Task.FromResult(reply));
        var chat = OpenFixture(transcript, provider);

        await AskAsync(chat, "What did they say about returns?");
        await AskAsync(chat, "Explain that detail about returns.");

        Assert.Equal(2, provider.Requests.Count);
        Assert.Null(provider.Requests[1].PreviousTurn);
    }

    [Fact]
    public async Task CompoundCitationWithoutIndependentSupportDoesNotYieldAnIsolatedPlaybackTime()
    {
        var transcript = GroundingTranscript(
            "The meeting opened with the quarterly budget review.",
            "Maria presented the axolotl conservation project.");
        var provider = new SectionAnswerProvider((_, _, _) => Task.FromResult(
            "Maria presented the axolotl conservation project. [S1]"));
        var chat = OpenFixture(transcript, provider);
        string? copy = null;
        chat.CopyToClipboard = text =>
        {
            copy = text;
            return Task.CompletedTask;
        };

        await AskAsync(chat, "What did Maria present?");
        var entry = Assert.Single(chat.Entries);
        var chip = Assert.Single(entry.Lead!.Citations);
        Assert.Equal("S1-S2", Assert.Single(Assert.Single(provider.Requests).Evidence).CitationId);
        Assert.True(chip.SeekCommand.CanExecute(null));
        Assert.Equal("Full passage 00:00–00:20", chip.Display);
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.DoesNotContain("00:00–00:10", copy, StringComparison.Ordinal);
        Assert.Contains("unsupported part of a source label", copy, StringComparison.Ordinal);
        Assert.Contains("[full source passage 00:00–00:20]", copy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedAndMissingClipboardCanBeRetriedOnTheSameAnswer()
    {
        var chat = OpenFixture(GroundingTranscript("The budget was approved."),
            new SectionAnswerProvider((_, _, _) => Task.FromResult("- The budget was approved. [S1]")));
        await AskAsync(chat, "What happened to the budget?");
        var entry = Assert.Single(chat.Entries);

        await entry.CopyCommand.ExecuteAsync(null);
        Assert.NotNull(entry.CopyFailure);
        Assert.True(entry.CopyCommand.CanExecute(null));

        chat.CopyToClipboard = _ => throw new InvalidOperationException("Test clipboard error.");
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.NotNull(entry.CopyFailure);
        Assert.True(entry.CopyCommand.CanExecute(null));
        Assert.Null(entry.Failure);

        string? copy = null;
        chat.CopyToClipboard = text =>
        {
            copy = text;
            return Task.CompletedTask;
        };
        await entry.CopyCommand.ExecuteAsync(null);
        Assert.Null(entry.CopyFailure);
        Assert.Contains("The budget was approved.", copy, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ComputeBackend.Cpu, "cpu", "original transcript")]
    [InlineData(ComputeBackend.Vulkan, "vulkan build (offload unverified)", "tidied transcript by fixture-tidier")]
    [InlineData(ComputeBackend.Cuda, "cuda build (offload unverified)", "English translation by fixture-translator")]
    public async Task CopyIdentifiesTheEvidenceVersionAndServerBuild(ComputeBackend backend, string build, string version)
    {
        var source = GroundingTranscript("The budget was approved.");
        var document = backend switch
        {
            ComputeBackend.Vulkan => source with { TidyModelId = "fixture-tidier" },
            ComputeBackend.Cuda => source with
            {
                TranslatedTo = "en", TranslationModelId = "fixture-translator", TidyModelId = "fixture-tidier",
            },
            _ => source,
        };
        var answer = AnswerParser.Parse("- The budget was approved. [S1]") with { Backend = backend };
        string? copy = null;
        var entry = new ChatEntryViewModel("question", text =>
        {
            copy = text;
            return Task.CompletedTask;
        });
        entry.Complete(answer, CitationValidator.Validate(answer, document), [], document, _ => { });
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.Contains(build, entry.ModelLine, StringComparison.Ordinal);
        Assert.Contains(version, entry.ModelLine, StringComparison.Ordinal);
        Assert.Contains(build, copy, StringComparison.Ordinal);
        Assert.Contains(version, copy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyKeepsSpokenClockTextAndReplacesModelAuthoredTime()
    {
        var transcript = GroundingTranscript("The meeting starts at 08:30.");
        var answer = AnswerParser.Parse("- It starts at 08:30, mentioned at 45:05 [S1]");
        var validation = CitationValidator.Validate(answer, transcript);
        string? copy = null;
        var entry = new ChatEntryViewModel("question", text =>
        {
            copy = text;
            return Task.CompletedTask;
        });
        entry.Complete(answer, validation, [], transcript, _ => { });
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.Contains("08:30", Assert.Single(entry.Bullets).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("45:05", Assert.Single(entry.Bullets).Text, StringComparison.Ordinal);
        Assert.Contains("08:30", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("45:05", copy, StringComparison.Ordinal);
        Assert.Contains("[unverified time]", copy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidCitationChipsNeverSeekOrExportPlaybackTimes()
    {
        var transcript = GroundingTranscript("Late remarks.", "Earlier remarks.", "", "Beyond the recording.");
        transcript = transcript with
        {
            AudioDuration = TimeSpan.FromSeconds(28),
            Segments =
            [
                transcript.Segments[0] with { Start = TimeSpan.FromSeconds(22), End = TimeSpan.FromSeconds(24) },
                transcript.Segments[1],
                transcript.Segments[2],
                transcript.Segments[3],
            ],
        };
        var answer = AnswerParser.Parse("- Reverse [S1-S2]\n- No speech [S3]\n- Past ending [S4]");
        string? copy = null;
        var entry = new ChatEntryViewModel("question", text =>
        {
            copy = text;
            return Task.CompletedTask;
        });
        entry.Complete(answer, CitationValidator.Validate(answer, transcript), [], transcript,
            _ => throw new InvalidOperationException("Invalid source sought."));
        await entry.CopyCommand.ExecuteAsync(null);

        Assert.All(entry.Bullets.SelectMany(bullet => bullet.Citations), chip =>
        {
            Assert.False(chip.SeekCommand.CanExecute(null));
            Assert.Equal("?", chip.Display);
            chip.SeekCommand.Execute(null);
        });
        Assert.DoesNotContain("00:", copy, StringComparison.Ordinal);
        Assert.Contains("invalid timestamps", copy, StringComparison.Ordinal);
        Assert.Contains("contains no transcript text", copy, StringComparison.Ordinal);
        Assert.Contains("extends past the end", copy, StringComparison.Ordinal);
    }

    private static TranscriptDocument GroundingTranscript(params string[] lines) => new()
    {
        AudioDuration = TimeSpan.FromSeconds(lines.Length * 10),
        Segments = lines.Select((line, index) => new TranscriptSegment
        {
            Text = line,
            Start = TimeSpan.FromSeconds(index * 10),
            End = TimeSpan.FromSeconds(index * 10 + 10),
        }).ToArray(),
    };
}
