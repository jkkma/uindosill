using Parakeet.Core.Transcription;

namespace Parakeet.Tests;

internal static class TranscriptFixtures
{
    internal static TranscriptDocument Transcript(params string[] texts) =>
        Create(texts, includeDuration: true);

    internal static TranscriptDocument WithoutDuration(params string[] texts) =>
        Create(texts, includeDuration: false);

    private static TranscriptDocument Create(string[] texts, bool includeDuration)
    {
        const int secondsPerSegment = 10;
        var segments = new TranscriptSegment[texts.Length];
        for (var index = 0; index < texts.Length; index++)
        {
            segments[index] = new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(index * secondsPerSegment),
                End = TimeSpan.FromSeconds((index + 1) * secondsPerSegment),
                Text = texts[index],
            };
        }

        return new TranscriptDocument
        {
            Segments = segments,
            AudioDuration = includeDuration ? TimeSpan.FromSeconds(texts.Length * secondsPerSegment) : null,
        };
    }
}
