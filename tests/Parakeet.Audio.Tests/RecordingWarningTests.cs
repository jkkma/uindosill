using NAudio.Wave;
using Parakeet.Core.Audio;

namespace Parakeet.Audio.Tests;

public class RecordingWarningTests
{
    private sealed class FailingDecoder : ISampleProvider, IDisposable
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        private bool _read;
        public int Read(float[] buffer, int offset, int count)
        {
            if (_read)
            {
                throw new IOException("Failed at C:\\Private\\meeting.m4a\nUnsafe diagnostic");
            }
            _read = true;
            return 16_000;
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task DecoderErrorsKeepTheStopTimeButDoNotExposeSystemDiagnosticsInExports()
    {
        var decoder = new FailingDecoder();
        await using IAudioSource source = new MediaFoundationAudioSource(decoder, decoder, "meeting.m4a", null, (_, _) => null);
        Assert.Null(source.RecordingWarning);
        await foreach (var _ in source.ReadAsync()) { }
        Assert.Contains("Private", source.Damage, StringComparison.Ordinal);
        Assert.Equal("Partial transcript. Decoding stopped at 00:00:01: the decoder reported an error.", source.RecordingWarning);
    }
}
