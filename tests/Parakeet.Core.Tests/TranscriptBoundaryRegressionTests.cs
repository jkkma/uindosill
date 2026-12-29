using Parakeet.Core.Diarisation;
using Parakeet.Core.Formatting;
using Parakeet.Core.Licensing;
using Parakeet.Core.Models;
using Parakeet.Core.Segmentation;
using Parakeet.Core.Transcription;

namespace Parakeet.Core.Tests;

public class TranscriptBoundaryRegressionTests
{
    [Theory]
    [InlineData("speakerTurns", "{}")]
    [InlineData("speakerFolds", "\"bad\"")]
    [InlineData("backend", "\"999\"")]
    [InlineData("speakerBackend", "\"1\"")]
    [InlineData("translationBackend", "\"Cpu,Vulkan\"")]
    [InlineData("speakerFolds", """[{"from":"A","into":"B","overlapSec":1e40}]""")]
    [InlineData("speakerFolds", """[{"from":"A","into":"B","overlapSec":1,"runnerUpSec":-1e400}]""")]
    public void MalformedProvenanceCannotDisappearOrPoisonTheNextExport(string name, string value)
    {
        Assert.Throws<FormatException>(() => JsonTranscriptReader.Read($$"""{"segments":[],"{{name}}":{{value}}}"""));
    }

    [Theory]
    [InlineData("1e40")]
    [InlineData("8e28")]
    [InlineData("-1e40")]
    public void UnexportableWordConfidenceIsRejectedAtImport(string value)
    {
        var json = $$$"""
            {"segments":[{"text":"yes","start":0,"end":1,"words":[{"w":"yes","start":0,"end":1,"conf":{{{value}}}}]}]}
            """;
        var error = Assert.Throws<FormatException>(() => JsonTranscriptReader.Read(json));
        Assert.Contains("conf", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OlderNullArraysAndNamedBackendsStillRoundTripWithTheRequestedLineEndings()
    {
        var document = JsonTranscriptReader.Read(
            """{"segments":[],"speakerTurns":null,"speakerFolds":null,"backend":"WeBgPu"}""");
        Assert.Empty(document.SpeakerTurns);
        Assert.Empty(document.SpeakerFolds);
        Assert.Equal(ComputeBackend.WebGpu, document.Backend);
        var lf = TranscriptFormats.Json.Format(document);
        Assert.Contains('\n', lf);
        Assert.DoesNotContain('\r', lf);
        var crlf = TranscriptFormats.Json.Format(document, new TranscriptFormatOptions { NewLine = "\r\n" });
        Assert.Equal(lf.Replace("\n", "\r\n", StringComparison.Ordinal), crlf);
        Assert.Equal(document.Backend, JsonTranscriptReader.Read(crlf).Backend);
    }

    [Fact]
    public void FormatsAcceptTheirOwnExtensions()
    {
        foreach (var formatter in TranscriptFormats.All)
        {
            Assert.Same(formatter, TranscriptFormats.Get(formatter.FileExtension.ToUpperInvariant()));
        }
    }

    [Fact]
    public void RttmRejectsTheMissingSpeakerSentinelButPreservesAnOrdinaryLabel()
    {
        var reserved = AudacityLabels.Parse("0\t1\t<NA>");
        Assert.Throws<ArgumentException>(() => RttmFile.Write(reserved.Turns, "meeting"));
        var valid = AudacityLabels.Parse("0\t1\tHost A");
        Assert.Equal("Host_A", Assert.Single(RttmFile.Parse(RttmFile.Write(valid.Turns, "meeting")).Turns).Speaker);
    }

    [Theory]
    [InlineData("0\t1e20\tHost")]
    [InlineData("1e20\t2e20\tHost")]
    [InlineData("0\t922337203685.4775\tHost")]
    public void AudacityTimesMustFitTheTimeline(string labels) =>
        Assert.Throws<FormatException>(() => AudacityLabels.Parse(labels));

    [Fact]
    public void RttmValidatesTheRoundedFieldsBeforeWriting()
    {
        var atLimit = new SpeakerTurn { Start = TimeSpan.Zero, End = TimeSpan.MaxValue, Speaker = "Host" };
        var totalOverLimit = atLimit with { Start = TimeSpan.MaxValue - TimeSpan.FromSeconds(1) };
        var durationOverLimit = atLimit with { Start = TimeSpan.MinValue };
        foreach (var turn in new[] { atLimit, totalOverLimit, durationOverLimit })
        {
            var error = Assert.Throws<ArgumentException>(() => RttmFile.Write([turn], "meeting"));
            Assert.Contains("exceeds the supported time range", error.Message, StringComparison.Ordinal);
        }

        var belowLimit = atLimit with { End = TimeSpan.MaxValue - TimeSpan.FromMilliseconds(10) };
        var roundTripped = Assert.Single(RttmFile.Parse(RttmFile.Write([belowLimit], "meeting")).Turns);
        Assert.True(roundTripped.End < TimeSpan.MaxValue);
        Assert.Equal(belowLimit.Speaker, roundTripped.Speaker);
    }

    [Fact]
    public void NaNIsNotAConfidenceOrDetectionThreshold()
    {
        var transcription = new TranscriptionOptions { LowConfidenceThreshold = float.NaN };
        var opening = new VoiceActivityOptions { SpeechProbability = float.NaN };
        var closing = new VoiceActivityOptions { SilenceProbability = float.NaN };
        Assert.Equal("LowConfidenceThreshold", Assert.Throws<ArgumentOutOfRangeException>(transcription.Validate).ParamName);
        Assert.Equal("SpeechProbability", Assert.Throws<ArgumentOutOfRangeException>(opening.Validate).ParamName);
        Assert.Equal("SilenceProbability", Assert.Throws<ArgumentOutOfRangeException>(closing.Validate).ParamName);
        (transcription with { LowConfidenceThreshold = null }).Validate();
        (closing with { SilenceProbability = 0 }).Validate();
    }

    private static TranscriptSegment Timed(params string[] words) => new()
    {
        Text = string.Join(' ', words),
        Start = TimeSpan.Zero,
        End = TimeSpan.FromSeconds(words.Length),
        Words = words.Select((text, i) => new TranscriptWord
        {
            Text = text,
            Start = TimeSpan.FromSeconds(i),
            End = TimeSpan.FromSeconds(i + 1),
        }).ToArray(),
    };

    [Fact]
    public void BlankOrPartialWordTimingsCannotEraseTheSegment()
    {
        foreach (var partial in new[] { Timed(" ", " "), Timed("hello") })
        {
            var segment = partial with { Text = "hello there" };
            var cue = Assert.Single(SubtitleCueBuilder.Build([segment]));
            Assert.Equal(segment.Text, cue.Text);
            Assert.Empty(cue.LineWords);
            var vtt = TranscriptFormats.WordTimedVtt.Format(new TranscriptDocument { Segments = [segment] });
            Assert.Contains("hello there", vtt, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("no way", "now", "ay")]
    [InlineData("don't", "do", "n't")]
    [InlineData("Really?", "Really", "?")]
    [InlineData("前noway", "前no", "way")]
    [InlineData("本日？", "本日", "？")]
    public void TimingsWithDifferentWordBoundariesCannotChangeSubtitleText(string text, string first, string second)
    {
        var segment = Timed(first, second) with { Text = text };
        var cue = Assert.Single(SubtitleCueBuilder.Build([segment]));
        Assert.Equal(text, cue.Text);
        Assert.Empty(cue.LineWords);

        var document = new TranscriptDocument { Segments = [segment] };
        Assert.Equal(TranscriptFormats.Vtt.Format(document), TranscriptFormats.WordTimedVtt.Format(document));
    }

    [Theory]
    [InlineData(" \tno\u00a0  way!\t", "  no ", "way! ", "no way!")]
    [InlineData("Really ?", "Really", "?", "Really ?")]
    [InlineData("𠮟OK!", "𠮟", "OK!", "𠮟 OK!")]
    [InlineData("本日、次", "本日、", "次", "本日、 次")]
    [InlineData("か\u3099次", "か\u3099", "次", "か\u3099 次")]
    public void FaithfulTimedTokensKeepTheirTimings(string text, string first, string second, string expected)
    {
        var segment = Timed(first, second) with { Text = text };
        var cue = Assert.Single(SubtitleCueBuilder.Build([segment]));
        Assert.Equal(expected, cue.Text);
        Assert.Equal(segment.Words, cue.Words);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void TimedJapaneseWrapsWithinColumnsAndKeepsEveryMeasuredWord(int lines)
    {
        var words = Enumerable.Repeat("一二三四五六七八九十", 5).ToArray();
        var segment = Timed(words) with { Text = string.Concat(words) };
        var options = new SubtitleOptions { MaxLines = lines };
        var cues = SubtitleCueBuilder.Build([segment], options);
        Assert.Equal((words.Length + lines - 1) / lines, cues.Count);
        Assert.Equal(segment.Words, cues.SelectMany(cue => cue.Words));
        Assert.All(cues, cue =>
        {
            Assert.InRange(cue.Lines.Count, 1, lines);
            Assert.All(cue.Lines, line => Assert.InRange(CjkLineBreaking.Columns(line), 1, options.MaxCjkColumns));
        });
    }

    [Fact]
    public void CleanupNoticesDisclosePossibleReplacements()
    {
        var document = TranscriptDocument.Empty with { TidyModelId = "cleanup" };
        foreach (var format in new[] { TranscriptFormats.Vtt, TranscriptFormats.WordTimedVtt })
        {
            Assert.Contains("replace words", format.Format(document), StringComparison.Ordinal);
        }
        Assert.Contains("replace words", Assert.Single(ModelCatalog.Default.TidyingModels).Notes, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderedNoticesPreserveUnicodeAndIdentifyArchivedSource()
    {
        var opus = Attributions.Get(Attributions.OpusMtBibleBigMulEn).ToPlainText();
        Assert.Contains("mul→deu+eng+nld", opus, StringComparison.Ordinal);
        Assert.Contains("§4(d)", opus, StringComparison.Ordinal);
        Assert.Contains("Union’s", opus, StringComparison.Ordinal);
        var nemo = Assert.Single(Attributions.Components, row => row.Component.StartsWith("NVIDIA NeMo", StringComparison.Ordinal));
        Assert.Contains("attic/sortformer/uindosill_engines/_vendor/nemo/", nemo.Component, StringComparison.Ordinal);
        Assert.Contains("do not redistribute", nemo.Notes, StringComparison.Ordinal);
    }
}
