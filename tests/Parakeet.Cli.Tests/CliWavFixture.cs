using Parakeet.Audio;

namespace Parakeet.Cli.Tests;

internal static class CliWavFixture
{
    public static string WriteSeededSpeech(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        var rate = 16_000;
        var samples = new float[rate * 4];
        var random = new Random(11);

        for (var i = 0; i < samples.Length; i++)
        {
            var second = i / (double)rate;
            samples[i] = second is > 0.5 and < 3.2
                ? (float)(0.5 * Math.Sin(2 * Math.PI * 200 * i / rate))
                : (float)(random.NextDouble() * 0.001 - 0.0005);
        }

        WavWriter.WriteFile(path, samples, rate);
        return path;
    }

    public static string WriteTone(string path, double seconds)
    {
        var rate = 16_000;
        var samples = new float[(int)(seconds * rate)];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 200 * i / rate));
        }

        WavWriter.WriteFile(path, samples, rate);
        return path;
    }

    public static string WriteMultipart(string path, params (double Seconds, bool Loud)[] parts)
    {
        var rate = 16_000;
        var samples = new List<float>();
        var random = new Random(11);

        foreach (var (seconds, loud) in parts)
        {
            var count = (int)(seconds * rate);
            for (var i = 0; i < count; i++)
            {
                samples.Add(loud
                    ? (float)(0.5 * Math.Sin(2 * Math.PI * 200 * i / rate))
                    : (float)(random.NextDouble() * 0.001 - 0.0005));
            }
        }

        WavWriter.WriteFile(path, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(samples), rate);
        return path;
    }
}
