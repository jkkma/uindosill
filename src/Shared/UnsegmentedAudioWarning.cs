using System.Globalization;
using Parakeet.Core.Segmentation;
using Parakeet.Core.Transcription;

namespace Parakeet;

internal static class UnsegmentedAudioWarning
{
    internal static string? Describe(
        ITranscriptionEngine engine, TranscriptDocument document, string detectorAdvice, string gateAdvice)
    {
        if (document.IsEmpty
            || (engine as SegmentingTranscriptionEngine)?.LastSegmentationReport is not { UnsegmentedAudibleIsMaterial: true } report)
        {
            return null;
        }

        // A detector can reject music and ambience. A gate can miss speech below its threshold.
        if (!string.Equals(report.SpeechDetector, StreamingSegmenter.EnergyGateName, StringComparison.Ordinal))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{report.UnsegmentedAudibleAudio.TotalSeconds:0.#} s of audio above {report.AudibleThresholdDb:0} dBFS was " +
                $"judged not to be speech by {report.SpeechDetector} and was not decoded: music, ambience, or speech it " +
                $"missed. {detectorAdvice}");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{report.UnsegmentedAudibleAudio.TotalSeconds:0.#} s of audio above {report.AudibleThresholdDb:0} dBFS sat below " +
            $"the voice-activity gate and was not decoded. {gateAdvice}");
    }
}
