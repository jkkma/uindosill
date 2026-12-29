namespace Parakeet.Cli.Tests;

/// <summary>
/// The <c>--vk-disable-bf16</c> flag and its opposite, <c>--vk-bf16</c>, checked against the real
/// command specs rather than a fixture: a flag is worthless if it is declared on a command that
/// never loads a model, or missing from one that does. The workaround is on by default (see
/// <c>CohereOptions.DisableVulkanBFloat16</c>), so the second flag is the one that changes
/// anything, and the first is kept so commands written before the flip still run.
/// </summary>
public class VulkanFlagTests
{
    private const string Flag = "vk-disable-bf16";
    private const string KeepFlag = "vk-bf16";

    [Theory]
    [InlineData("transcribe", Flag)]
    [InlineData("bench", Flag)]
    [InlineData("transcribe", KeepFlag)]
    [InlineData("bench", KeepFlag)]
    public void BothFlagsAreAcceptedWhereverAModelIsLoaded(string command, string flag)
    {
        var spec = command == "transcribe" ? Commands.Transcribe : Commands.Bench;
        var parsed = CommandLineParser.Parse(spec, ["audio.m4a", $"--{flag}"]);

        Assert.False(parsed.HasErrors);
        Assert.True(parsed.HasFlag(flag));

        if (flag == KeepFlag)
        {
            var option = Assert.Single(spec.Options, o => o.Name == KeepFlag);
            Assert.False(option.TakesValue);
            Assert.False(string.IsNullOrWhiteSpace(option.Help));
        }
    }

    [Fact]
    public void ItIsAbsentUnlessAskedFor()
    {
        var parsed = CommandLineParser.Parse(Commands.Transcribe, ["audio.m4a"]);

        Assert.False(parsed.HasErrors);
        Assert.False(parsed.HasFlag(Flag));
    }

    [Fact]
    public void ItTakesNoValue()
    {
        var parsed = CommandLineParser.Parse(Commands.Transcribe, ["audio.m4a", "--vk-disable-bf16=1"]);

        Assert.True(parsed.HasErrors);
    }

    [Fact]
    public void ItIsDocumentedInHelp()
    {
        // The failure it works around is a NULL from the load entry point with no message, so the
        // only way anyone finds this flag is by reading it here or in the error text.
        var option = Assert.Single(Commands.Transcribe.Options, o => o.Name == Flag);

        Assert.False(option.TakesValue);
        Assert.False(string.IsNullOrWhiteSpace(option.Help));
    }

    [Fact]
    public void TheWorkaroundIsOnUnlessTheOppositeFlagIsGiven()
    {
        // The default with neither flag; the same with the old flag spelling it out; off only when
        // asked. Checked through the resolver both commands call, so the CLI cannot silently
        // disagree with CohereOptions about the default.
        Assert.True(EngineFactory.ParseVulkanBFloat16(disableRequested: false, keepRequested: false));
        Assert.True(EngineFactory.ParseVulkanBFloat16(disableRequested: true, keepRequested: false));
        Assert.False(EngineFactory.ParseVulkanBFloat16(disableRequested: false, keepRequested: true));
    }

    [Fact]
    public void BothFlagsTogetherIsAUsageError()
    {
        // Precedence would make one of them a silent no-op, and the whole point of both is that
        // the load either works or does not depending on which one won.
        var ex = Assert.Throws<CliUsageException>(
            () => EngineFactory.ParseVulkanBFloat16(disableRequested: true, keepRequested: true));

        Assert.Contains("--vk-bf16", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--vk-disable-bf16", ex.Message, StringComparison.Ordinal);
    }
}
