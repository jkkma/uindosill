using Parakeet.Audio.Integrity;

namespace Parakeet.Audio.Tests;

public sealed class OggOpusAudioSourceTests
{
    // Generated with the pinned ffmpeg:
    // -f lavfi -i sine=frequency=440:sample_rate=48000:duration=2.5
    // -c:a opus -strict experimental -b:a 12k -fflags +bitexact sine.opus
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "sine.opus");

    [Fact]
    public async Task ValidPagesAreForwardedUnchanged()
    {
        var recording = await File.ReadAllBytesAsync(Fixture, TestContext.Current.CancellationToken);
        using var input = new MemoryStream(recording);
        using var forwarded = new MemoryStream();

        Assert.Null(await OggOpusInput.CopyAsync(input, forwarded, TestContext.Current.CancellationToken));
        Assert.Equal(recording, forwarded.ToArray());
        Assert.True(OggOpusInput.TryProbe(Fixture, 48_000, out var duration));
        Assert.Equal(TimeSpan.FromSeconds(2.5), duration);
    }

    [Theory]
    [InlineData("end-of-stream", "end-of-stream")]
    [InlineData("truncated page", "middle of a page")]
    [InlineData("checksum", "checksum mismatch")]
    [InlineData("gap", "missing or out-of-order")]
    public async Task StructuralDamageIsReportedWithoutForwardingTheAffectedPage(string mutation, string diagnostic)
    {
        var recording = await File.ReadAllBytesAsync(Fixture, TestContext.Current.CancellationToken);
        var starts = PageStarts(recording);
        var final = starts[^1];
        var affected = mutation == "gap" ? starts[^2] : final;
        switch (mutation)
        {
            case "end-of-stream":
                recording = recording[..final];
                break;
            case "truncated page":
                recording = recording[..^1];
                break;
            case "checksum":
                recording[^1] ^= 1;
                break;
            case "gap":
                recording = [.. recording[..affected], .. recording[final..]];
                break;
        }

        using var input = new MemoryStream(recording);
        using var forwarded = new MemoryStream();
        var issue = await OggOpusInput.CopyAsync(input, forwarded, TestContext.Current.CancellationToken);

        Assert.Contains(diagnostic, issue);
        Assert.Equal(recording[..affected], forwarded.ToArray());
    }

    [Fact]
    public async Task BundledDecoderReadsOpusUnderEitherExtensionAndWhenRenamed()
    {
        RequireBundledDecoder();
        var ct = TestContext.Current.CancellationToken;
        var directory = TestTemp.NewDirectory("uindosill-ogg-opus");
        try
        {
            float[]? first = null;
            foreach (var name in new[] { "sample.opus", "sample.ogg", "sample.oga", "音声 [sample].mp3" })
            {
                var path = Path.Combine(directory, name);
                File.Copy(Fixture, path);
                await using var source = AudioSources.Open(path);
                Assert.IsType<OggOpusAudioSource>(source);
                Assert.Equal(48_000, source.SampleRate);
                Assert.Equal(TimeSpan.FromSeconds(2.5), source.Duration);

                var samples = new List<float>();
                await foreach (var block in source.ReadAsync(ct))
                {
                    samples.AddRange(block.Span);
                }

                Assert.Equal(120_000, samples.Count);
                Assert.Equal(TimeSpan.FromSeconds(2.5), source.Duration);
                Assert.Contains(samples, value => value > .05f);
                Assert.Null(source.RecordingWarning);
                Assert.Null(source.Damage);
                var decoded = samples.ToArray();
                first ??= decoded;
                Assert.Equal(first, decoded);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ChainedOpusStreamsDecodeToOneContinuousRecording()
    {
        RequireBundledDecoder();
        var ct = TestContext.Current.CancellationToken;
        // Same generator as sine.opus, with 608 Hz for 1.5 seconds and a different Ogg stream serial.
        var second = Path.Combine(AppContext.BaseDirectory, "Fixtures", "second-sine.opus");
        var path = TestTemp.NewPath("chained.opus");
        try
        {
            await using (var chain = File.Create(path))
            {
                await chain.WriteAsync(await File.ReadAllBytesAsync(Fixture, ct), ct);
                await chain.WriteAsync(await File.ReadAllBytesAsync(second, ct), ct);
            }

            await using var source = AudioSources.Open(path);
            Assert.Null(source.Duration);
            var count = 0;
            await foreach (var block in source.ReadAsync(ct))
            {
                count += block.Length;
            }

            Assert.Equal(192_000, count);
            Assert.Equal(TimeSpan.FromSeconds(4), source.Duration);
            Assert.Null(source.RecordingWarning);
            Assert.Null(source.Damage);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task PageAlignedTruncationKeepsAudioWithAPartialWarning()
    {
        RequireBundledDecoder();
        var ct = TestContext.Current.CancellationToken;
        var recording = await File.ReadAllBytesAsync(Fixture, ct);
        var path = TestTemp.NewPath("sample.opus");
        try
        {
            await File.WriteAllBytesAsync(path, recording[..PageStarts(recording)[^1]], ct);
            await using var source = AudioSources.Open(path);
            Assert.Null(source.Duration);
            var frames = 0;
            await foreach (var block in source.ReadAsync(ct))
            {
                frames += block.Length;
            }

            Assert.InRange(frames, 48_000, 119_999);
            Assert.Contains("end-of-stream", source.Damage);
            Assert.StartsWith("Partial transcript.", source.RecordingWarning);
            Assert.DoesNotContain(path, source.RecordingWarning, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CancellingDuringReadClosesTheInputAndAllowsReopening()
    {
        RequireBundledDecoder();
        var path = TestTemp.NewPath("sample.opus");
        try
        {
            File.Copy(Fixture, path);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await using (var source = AudioSources.Open(path))
            await using (var enumerator = source.ReadAsync(cancel.Token).GetAsyncEnumerator())
            {
                Assert.True(await enumerator.MoveNextAsync());
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
            }

            // Move proves the read handle has closed on Windows, and opening again gives the same probe.
            File.Move(path, path + ".ogg");
            await using var reopened = AudioSources.Open(path + ".ogg");
            Assert.Equal(TimeSpan.FromSeconds(2.5), reopened.Duration);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".ogg");
        }
    }

    private static List<int> PageStarts(byte[] recording)
    {
        var starts = new List<int>();
        for (var offset = 0; offset < recording.Length;)
        {
            starts.Add(offset);
            int entries = recording[offset + 26];
            offset += 27;
            var payload = 0;
            foreach (var length in recording.AsSpan(offset, entries))
            {
                payload += length;
            }

            offset += entries + payload;
        }

        return starts;
    }

    private static void RequireBundledDecoder() =>
        Assert.SkipWhen(!OperatingSystem.IsWindows() || BundledFfmpeg.Find(AppContext.BaseDirectory) is null,
            "Requires the bundled Windows FFmpeg decoder.");
}
