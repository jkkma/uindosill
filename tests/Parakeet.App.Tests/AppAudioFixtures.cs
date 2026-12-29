using Parakeet.Audio;

namespace Parakeet.App.Tests;

internal static class AppAudioFixtures
{
    /// <summary>Writes four seconds of test speech-shaped audio at the requested sample rate.</summary>
    internal static string WriteSpeechWav(string directory, string name, int sampleRate = 16_000)
    {
        var path = Path.Combine(directory, name);
        var samples = new float[sampleRate * 4];
        var random = new Random(5);

        for (var i = 0; i < samples.Length; i++)
        {
            var second = i / (double)sampleRate;
            samples[i] = second is > 0.5 and < 3.2
                ? (float)(0.5 * Math.Sin(2 * Math.PI * 200 * second))
                : (float)(random.NextDouble() * 0.001 - 0.0005);
        }

        WavWriter.WriteFile(path, samples, sampleRate);
        return path;
    }
}
